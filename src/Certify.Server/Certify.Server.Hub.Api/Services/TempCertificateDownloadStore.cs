using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Certify.Models.Hub;

namespace Certify.Server.Hub.Api.Services
{
    public sealed class TempCertificateDownloadPayload
    {
        public required byte[] Content { get; init; }
        public required string ContentType { get; init; }
        public required string FileName { get; init; }
        public required string Format { get; init; }
        public required string InstanceId { get; init; }
        public required string ManagedCertId { get; init; }
        public string? OwnerPrincipalId { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public required int MaxDownloads { get; init; }
    }

    public sealed class StagedTempDownload
    {
        public required string Token { get; init; }
        public required string FileExtension { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public required int MaxDownloads { get; init; }
    }

    public sealed class StageTempDownloadOutcome
    {
        public bool IsSuccess { get; init; }
        public bool IsAtCapacity { get; init; }
        public string? ErrorMessage { get; init; }
        public TempCertificateDownloadResponse? Response { get; init; }
    }

    /// <summary>
    /// In-memory store for short-lived, capability-URL certificate downloads.
    /// Entries expire automatically, are removed once their download budget is exhausted,
    /// can be revoked early, and are never persisted to disk.
    /// </summary>
    public class TempCertificateDownloadStore
    {
        public const int DefaultTtlSeconds = 120;
        public const int MaxTtlSeconds = 300;
        public const int DefaultMaxDownloads = 1;
        public const int MaxDownloadsLimit = 20;
        public const int MaxActiveEntries = 500;

        private static readonly Regex PemCertRegex = new(
            "-----BEGIN CERTIFICATE-----[^-]+-----END CERTIFICATE-----",
            RegexOptions.Compiled);

        private static readonly Regex PemKeyRegex = new(
            "-----BEGIN (?:RSA |EC )?PRIVATE KEY-----[^-]+-----END (?:RSA |EC )?PRIVATE KEY-----",
            RegexOptions.Compiled);

        private sealed class Entry
        {
            public required TempCertificateDownloadPayload Payload { get; init; }
            public int RemainingDownloads;
        }

        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly TimeProvider _timeProvider;

        public TempCertificateDownloadStore(TimeProvider? timeProvider = null)
        {
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public static int NormalizeTtlSeconds(int requested)
        {
            if (requested <= 0)
            {
                return DefaultTtlSeconds;
            }

            return Math.Min(requested, MaxTtlSeconds);
        }

        public static int NormalizeMaxDownloads(int requested)
        {
            if (requested <= 0)
            {
                return DefaultMaxDownloads;
            }

            return Math.Min(requested, MaxDownloadsLimit);
        }

        public static string NormalizeToken(string rawToken)
        {
            if (string.IsNullOrWhiteSpace(rawToken))
            {
                return string.Empty;
            }

            var trimmed = rawToken.Trim();
            var dotIndex = trimmed.IndexOf('.');
            return dotIndex > 0 ? trimmed.Substring(0, dotIndex) : trimmed;
        }

        public static string GeneratePassphrase()
        {
            return Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        }

        public static (string ContentType, string FileExtension, string FileName) GetFormatMetadata(string format)
        {
            var normalized = string.IsNullOrWhiteSpace(format) ? "pfx" : format.Trim().ToLowerInvariant();
            if (normalized == "pfx")
            {
                return ("application/x-pkcs12", ".pfx", "certificate.pfx");
            }

            return ("text/plain", ".pem", $"{normalized}.pem");
        }

        public static (string NormalizedFormat, string ExportFormat, bool WantsReencryptedPfx) ResolveExportFormat(TempCertificateDownloadRequest request)
        {
            var format = string.IsNullOrWhiteSpace(request.Format) ? "pfx" : request.Format.Trim().ToLowerInvariant();
            var wantsReencryptedPfx = format == "pfx" && (request.GeneratePassphrase || !string.IsNullOrEmpty(request.Passphrase));
            var exportFormat = wantsReencryptedPfx ? "pem_fullchain_key" : format;
            return (format, exportFormat, wantsReencryptedPfx);
        }

        /// <summary>
        /// Package (when PKCS#12 re-encryption is requested), stage, and build the download response for exported certificate bytes.
        /// </summary>
        public StageTempDownloadOutcome PrepareStagedDownload(
            byte[] exportedBytes,
            string instanceId,
            string managedCertId,
            string? ownerPrincipalId,
            TempCertificateDownloadRequest request,
            string? baseUrl)
        {
            var (format, _, wantsReencryptedPfx) = ResolveExportFormat(request);

            byte[] payloadBytes;
            string? effectivePassphrase = null;

            if (wantsReencryptedPfx)
            {
                effectivePassphrase = request.GeneratePassphrase
                    ? GeneratePassphrase()
                    : request.Passphrase;

                try
                {
                    payloadBytes = BuildPkcs12FromPem(exportedBytes, effectivePassphrase!);
                }
                catch (Exception ex)
                {
                    return new StageTempDownloadOutcome
                    {
                        IsSuccess = false,
                        ErrorMessage = $"Could not package PKCS#12 certificate: {ex.Message}"
                    };
                }
            }
            else
            {
                payloadBytes = exportedBytes;
            }

            var staged = Stage(
                payloadBytes,
                format,
                instanceId,
                managedCertId,
                ownerPrincipalId,
                request.TtlSeconds,
                request.MaxDownloads);

            if (staged == null)
            {
                return new StageTempDownloadOutcome
                {
                    IsSuccess = false,
                    IsAtCapacity = true,
                    ErrorMessage = "Too many active temporary certificate downloads. Try again shortly."
                };
            }

            var relativeUrl = $"/api/v1/certificate/temp/{staged.Token}{staged.FileExtension}";
            var normalizedBase = baseUrl?.Trim().TrimEnd('/');
            var downloadUrl = !string.IsNullOrWhiteSpace(normalizedBase)
                ? $"{normalizedBase}{relativeUrl}"
                : relativeUrl;

            return new StageTempDownloadOutcome
            {
                IsSuccess = true,
                Response = new TempCertificateDownloadResponse
                {
                    Token = staged.Token,
                    DownloadUrl = downloadUrl,
                    RelativeUrl = relativeUrl,
                    Passphrase = effectivePassphrase,
                    ExpiresAt = staged.ExpiresAt,
                    MaxDownloads = staged.MaxDownloads
                }
            };
        }

        /// <summary>
        /// Stage a certificate payload and return its capability token and metadata.
        /// Returns null if the store is at capacity after purging expired entries.
        /// </summary>
        public StagedTempDownload? Stage(
            byte[] content,
            string format,
            string instanceId,
            string managedCertId,
            string? ownerPrincipalId,
            int ttlSeconds,
            int maxDownloads)
        {
            PurgeExpired();

            if (_entries.Count >= MaxActiveEntries)
            {
                return null;
            }

            var effectiveTtl = NormalizeTtlSeconds(ttlSeconds);
            var effectiveMaxDownloads = NormalizeMaxDownloads(maxDownloads);
            var (contentType, extension, fileName) = GetFormatMetadata(format);
            var expiresAt = _timeProvider.GetUtcNow().AddSeconds(effectiveTtl);
            var token = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

            var entry = new Entry
            {
                Payload = new TempCertificateDownloadPayload
                {
                    Content = content,
                    ContentType = contentType,
                    FileName = fileName,
                    Format = string.IsNullOrWhiteSpace(format) ? "pfx" : format.Trim().ToLowerInvariant(),
                    InstanceId = instanceId,
                    ManagedCertId = managedCertId,
                    OwnerPrincipalId = ownerPrincipalId,
                    ExpiresAt = expiresAt,
                    MaxDownloads = effectiveMaxDownloads
                },
                RemainingDownloads = effectiveMaxDownloads
            };

            if (!_entries.TryAdd(token, entry))
            {
                return null;
            }

            return new StagedTempDownload
            {
                Token = token,
                FileExtension = extension,
                ExpiresAt = expiresAt,
                MaxDownloads = effectiveMaxDownloads
            };
        }

        /// <summary>
        /// Atomically consume one download from a staged token.
        /// Returns false if the token is unknown, expired, or has no downloads remaining.
        /// </summary>
        public bool TryConsume(string rawToken, out TempCertificateDownloadPayload? payload)
        {
            payload = null;
            var token = NormalizeToken(rawToken);
            if (string.IsNullOrEmpty(token))
            {
                return false;
            }

            if (!_entries.TryGetValue(token, out var entry))
            {
                return false;
            }

            if (_timeProvider.GetUtcNow() >= entry.Payload.ExpiresAt)
            {
                _entries.TryRemove(token, out _);
                return false;
            }

            var remaining = Interlocked.Decrement(ref entry.RemainingDownloads);
            if (remaining < 0)
            {
                _entries.TryRemove(token, out _);
                return false;
            }

            if (remaining == 0)
            {
                _entries.TryRemove(token, out _);
            }

            payload = entry.Payload;
            return true;
        }

        /// <summary>
        /// Revoke a staged token immediately. If <paramref name="requiredOwnerPrincipalId"/> is provided,
        /// revocation only succeeds when the entry belongs to that principal.
        /// </summary>
        public bool TryRevoke(string rawToken, string? requiredOwnerPrincipalId = null)
        {
            var token = NormalizeToken(rawToken);
            if (string.IsNullOrEmpty(token))
            {
                return false;
            }

            if (!_entries.TryGetValue(token, out var entry))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(requiredOwnerPrincipalId)
                && !string.Equals(entry.Payload.OwnerPrincipalId, requiredOwnerPrincipalId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return _entries.TryRemove(token, out _);
        }

        public void PurgeExpired()
        {
            var now = _timeProvider.GetUtcNow();
            foreach (var kvp in _entries)
            {
                if (now >= kvp.Value.Payload.ExpiresAt || Volatile.Read(ref kvp.Value.RemainingDownloads) <= 0)
                {
                    _entries.TryRemove(kvp.Key, out _);
                }
            }
        }

        /// <summary>
        /// Build a password-protected PKCS#12 archive (AES-256-CBC / SHA-256) from a PEM bundle containing
        /// the private key, end-entity certificate, and any intermediate certificates.
        /// </summary>
        public static byte[] BuildPkcs12FromPem(byte[] pemFullChainKeyBytes, string passphrase)
        {
            var pemText = Encoding.UTF8.GetString(pemFullChainKeyBytes);
            var certMatches = PemCertRegex.Matches(pemText);
            if (certMatches.Count == 0)
            {
                throw new InvalidOperationException("No certificate block was found in the exported PEM.");
            }

            var keyMatch = PemKeyRegex.Match(pemText);
            if (!keyMatch.Success)
            {
                throw new InvalidOperationException("No private key block was found in the exported PEM.");
            }

            var keyPem = keyMatch.Value;
            var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, iterationCount: 2048);

            var certContents = new Pkcs12SafeContents();
            var certsToDispose = new List<X509Certificate2>();

            try
            {
                for (var i = 0; i < certMatches.Count; i++)
                {
                    var cert = X509Certificate2.CreateFromPem(certMatches[i].Value);
                    certsToDispose.Add(cert);
                    certContents.AddCertificate(cert);
                }

                var keyContents = new Pkcs12SafeContents();
                using var endEntity = certsToDispose[0];
                using var rsaPublicKey = endEntity.GetRSAPublicKey();
                using var ecdsaPublicKey = rsaPublicKey == null ? endEntity.GetECDsaPublicKey() : null;

                if (rsaPublicKey != null)
                {
                    using var rsa = RSA.Create();
                    rsa.ImportFromPem(keyPem);
                    keyContents.AddShroudedKey(rsa, passphrase, pbe);
                }
                else if (ecdsaPublicKey != null)
                {
                    using var ecdsa = ECDsa.Create();
                    ecdsa.ImportFromPem(keyPem);
                    keyContents.AddShroudedKey(ecdsa, passphrase, pbe);
                }
                else
                {
                    throw new NotSupportedException("Only RSA and ECDSA certificates are supported for password-protected PKCS#12 packaging.");
                }

                var builder = new Pkcs12Builder();
                builder.AddSafeContentsEncrypted(certContents, passphrase, pbe);
                builder.AddSafeContentsUnencrypted(keyContents);
                builder.SealWithMac(passphrase, HashAlgorithmName.SHA256, iterationCount: 2048);
                return builder.Encode();
            }
            finally
            {
                foreach (var c in certsToDispose)
                {
                    c.Dispose();
                }
            }
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }
    }
}
