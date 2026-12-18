using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace Certify.Shared.Core.Utils.PKI
{
    /// <summary>
    /// Terminology from https://en.wikipedia.org/wiki/Chain_of_trust
    /// </summary>
    [Flags]
    public enum ExportFlags
    {
        EndEntityCertificate = 1,
        IntermediateCertificates = 4,
        RootCertificate = 6,
        PrivateKey = 8
    }

    public static class CertUtils
    {
        private const int EncryptedKeyIterationCount = 100_000;

        // id-alg-mtcProof, draft-ietf-plants-merkle-tree-certs
        private const string MerkleTreeProofOid = "1.3.6.1.5.5.7.6.67";

        /// <summary>
        /// Returns true for a Merkle Tree Certificate, which has an inclusion proof in place of a CA signature. Windows
        /// cannot verify these, so services which use the Windows TLS stack (e.g. IIS) cannot serve them usefully.
        /// </summary>
        public static bool IsMerkleTreeCertificate(X509Certificate2 cert) => cert?.SignatureAlgorithm?.Value == MerkleTreeProofOid;

        public static string CertDerToPem(byte[] der)
        {
            using var writer = new StringWriter();
            var certParser = new X509CertificateParser();
            using var pemWriter = new PemWriter(writer);
            pemWriter.WriteObject(certParser.ReadCertificate(der));
            writer.Flush();
            return writer.ToString();
        }

        /// <summary>
        /// Get PEM encoded cert bytes (intermediates only or full chain) from PFX bytes
        /// </summary>
        /// <param name="pfxData"></param>
        /// <param name="pwd">private key password</param>
        /// <param name="flags">Flags for component types to export</param>
        /// <param name="strictExport">If true, only export certificates from the PFX file, do not include certificates from the local certificate store</param>
        /// <param name="keyExportPwd">If set, the private key is exported as an encrypted PKCS#8 key protected by this password</param>
        /// <returns></returns>
        public static byte[] GetCertComponentsAsPEMBytes(byte[] pfxData, string pwd, ExportFlags flags, bool strictExport = false, string keyExportPwd = null)
        {
            var pem = GetCertComponentsAsPEMString(pfxData, pwd, flags, strictExport, keyExportPwd);
            return System.Text.Encoding.ASCII.GetBytes(pem);
        }

        public static string GetCertComponentsAsPEMString(byte[] pfxData, string pwd, ExportFlags flags, bool strictExport = false, string keyExportPwd = null)
        {
            // See also https://www.digicert.com/ssl-support/pem-ssl-creation.htm

            X509Certificate2 cert = null;
            X509Chain builtChain = null;
            try
            {
                using var writer = new StringWriter();
                var certParser = new X509CertificateParser();
                var pemWriter = new PemWriter(writer);

                // output in order of private key, primary cert, intermediates, root

                if (flags.HasFlag(ExportFlags.PrivateKey))
                {
                    var key = GetCertKeyPem(pfxData, pwd, keyExportPwd);
                    writer.Write(key);
                }

                // Try to get certificates from the original PFX chain first
                var originalCerts = GetCertificatesFromPfx(pfxData, pwd);

                var needsBuiltChain = !strictExport && (
                    flags.HasFlag(ExportFlags.IntermediateCertificates)
                    || flags.HasFlag(ExportFlags.RootCertificate)
                    || (flags.HasFlag(ExportFlags.EndEntityCertificate) && (originalCerts == null || originalCerts.Count == 0)));

                if (needsBuiltChain)
                {
                    // Build the system chain when we may need it for missing components; prefer loading the leaf public cert without importing the private key
                    try
                    {
                        if (originalCerts != null && originalCerts.Count > 0)
                        {
#if NET9_0_OR_GREATER
                            cert = X509CertificateLoader.LoadCertificate(originalCerts[0].GetEncoded());
#else
                            cert = new X509Certificate2(originalCerts[0].GetEncoded());
#endif
                        }
                        else
                        {
#if NET9_0_OR_GREATER
                            try
                            {
                                cert = X509CertificateLoader.LoadPkcs12(pfxData, pwd, X509KeyStorageFlags.EphemeralKeySet);
                            }
                            catch (CryptographicException)
                            {
                                // try again using blank pwd
                                cert = X509CertificateLoader.LoadPkcs12(pfxData, "", X509KeyStorageFlags.EphemeralKeySet);
                            }
#else
                            cert = new X509Certificate2(pfxData, pwd);
#endif
                        }

                        builtChain = new X509Chain();
                        builtChain.Build(cert);
                    }
                    catch (CryptographicException)
                    {
                        // OS cannot load the cert or build a chain (e.g. Merkle Tree Certificates or unsupported key algorithms), export what the PFX holds
                        builtChain?.Dispose();
                        builtChain = null;
                    }
                }

                // Export end entity certificate (leaf) - always prefer from PFX if available
                if (flags.HasFlag(ExportFlags.EndEntityCertificate))
                {
                    if (originalCerts != null && originalCerts.Count > 0)
                    {
                        // Use the end entity cert from PFX
                        pemWriter.WriteObject(originalCerts[0]);
                    }
                    else if (builtChain != null && builtChain.ChainElements.Count > 0)
                    {
                        // Fallback to built chain
                        var certBytes = builtChain.ChainElements[0].Certificate.Export(X509ContentType.Cert);
                        pemWriter.WriteObject(certParser.ReadCertificate(certBytes));
                    }
                }

                // Export intermediate certificates - blend from both sources if not strict
                if (flags.HasFlag(ExportFlags.IntermediateCertificates))
                {
                    ExportIntermediateCertificates(originalCerts, builtChain, certParser, pemWriter, strictExport);
                }

                // Export root certificate - only from built chain if not strict
                if (flags.HasFlag(ExportFlags.RootCertificate))
                {
                    ExportRootCertificate(originalCerts, builtChain, certParser, pemWriter);
                }

                writer.Flush();

                return writer.ToString();
            }
            finally
            {
                //cleanup cert so temp RSA keys get removed on disk
                cert?.Dispose();
                cert = null;
                builtChain?.Dispose();
            }
        }

        /// <summary>
        /// Extract certificates from PFX in their original order without rebuilding the chain
        /// </summary>
        /// <param name="pfxData">PFX file bytes</param>
        /// <param name="pwd">Password for the PFX</param>
        /// <returns>List of certificates in the order they appear in the PFX, or null if extraction fails</returns>
        private static System.Collections.Generic.List<Org.BouncyCastle.X509.X509Certificate> GetCertificatesFromPfx(byte[] pfxData, string pwd)
        {
            try
            {
                var certificates = new System.Collections.Generic.List<Org.BouncyCastle.X509.X509Certificate>();

                var pkcsStore = new Pkcs12StoreBuilder().Build();
                pkcsStore.Load(new MemoryStream(pfxData), (pwd ?? "").ToCharArray());

                // Find the end entity certificate (the one with a private key)
                var keyAlias = pkcsStore.Aliases
                                        .OfType<string>()
                                        .Where(a => pkcsStore.IsKeyEntry(a))
                                        .FirstOrDefault();

                if (keyAlias != null)
                {
                    // Get the certificate chain in the order stored in the PFX
                    var certChain = pkcsStore.GetCertificateChain(keyAlias);

                    if (certChain != null && certChain.Length > 0)
                    {
                        foreach (var entry in certChain)
                        {
                            certificates.Add(entry.Certificate);
                        }

                        return certificates;
                    }
                }

                // Fallback: if no key entry found or chain is empty, try to get all certificates
                foreach (string alias in pkcsStore.Aliases)
                {
                    if (pkcsStore.IsCertificateEntry(alias))
                    {
                        var certEntry = pkcsStore.GetCertificate(alias);
                        if (certEntry?.Certificate != null)
                        {
                            certificates.Add(certEntry.Certificate);
                        }
                    }
                }

                return certificates.Count > 0 ? certificates : null;
            }
            catch
            {
                // If we fail to extract from PFX, return null to trigger fallback to built chain
                return null;
            }
        }

        /// <summary>
        /// Export intermediate certificates, blending from PFX and built chain sources
        /// </summary>
        private static void ExportIntermediateCertificates(
            System.Collections.Generic.List<Org.BouncyCastle.X509.X509Certificate> originalCerts,
            X509Chain builtChain,
            X509CertificateParser certParser,
            PemWriter pemWriter, bool strictExport)
        {
            var exportedThumbprints = new System.Collections.Generic.HashSet<string>();

            // First, export intermediates from the original PFX (if available)
            // These are at positions 1 to (count-2), excluding first (end entity) and last (typically root, if present)
            if (originalCerts != null && originalCerts.Count > 1)
            {
                // Determine how many intermediates we have in the PFX
                // If we have 2 certs, the second could be intermediate or root - we'll export it as intermediate
                // If we have 3+ certs, we exclude the last one (assuming it's root)
                var intermediateCount = originalCerts.Count == 2 ? 1 : originalCerts.Count - 2;

                for (var i = 1; i <= intermediateCount; i++)
                {
                    if (i < originalCerts.Count)
                    {
                        var cert = originalCerts[i];
                        var thumbprint = System.BitConverter.ToString(cert.GetEncoded()).Replace("-", "");

                        pemWriter.WriteObject(cert);
                        exportedThumbprints.Add(thumbprint);
                    }
                }
            }

            if (!strictExport && builtChain != null)
            {
                // Now supplement with any missing intermediates from the built chain
                // Skip index 0 (end entity) and last index (root)
                for (var i = 1; i < builtChain.ChainElements.Count - 1; i++)
                {
                    var chainElement = builtChain.ChainElements[i];
                    var certBytes = chainElement.Certificate.Export(X509ContentType.Cert);
                    var thumbprint = System.BitConverter.ToString(certBytes).Replace("-", "");

                    // Only add if we haven't already exported this certificate
                    if (!exportedThumbprints.Contains(thumbprint))
                    {
                        pemWriter.WriteObject(certParser.ReadCertificate(certBytes));
                        exportedThumbprints.Add(thumbprint);
                    }
                }
            }
        }

        /// <summary>
        /// Export root certificate, preferring built chain as PFX typically doesn't include root
        /// </summary>
        private static void ExportRootCertificate(
            System.Collections.Generic.List<Org.BouncyCastle.X509.X509Certificate> originalCerts,
            X509Chain builtChain,
            X509CertificateParser certParser,
            PemWriter pemWriter)
        {
            Org.BouncyCastle.X509.X509Certificate rootCert = null;

            // Check if the PFX contains what appears to be a root certificate
            // This would be the last certificate in a chain of 3+ certificates, self-signed
            if (originalCerts != null && originalCerts.Count >= 3)
            {
                var lastCert = originalCerts[originalCerts.Count - 1];

                // Verify it's actually a root (self-signed: issuer == subject)
                if (lastCert.IssuerDN.Equivalent(lastCert.SubjectDN))
                {
                    rootCert = lastCert;
                }
            }

            // If we didn't find a root in the PFX, use the one from the built chain (even for strict export as the original archive will not contain the root, only the trust store does)
            if (rootCert == null && builtChain?.ChainElements.Count > 0)
            {
                var rootElement = builtChain.ChainElements[builtChain.ChainElements.Count - 1];
                var certBytes = rootElement.Certificate.Export(X509ContentType.Cert);
                rootCert = certParser.ReadCertificate(certBytes);
            }

            // Export the root certificate
            if (rootCert != null)
            {
                pemWriter.WriteObject(rootCert);
            }
        }

        /// <summary>
        /// Get PEM encoded private key bytes from PFX bytes
        /// </summary>
        /// <param name="pfxData"></param>
        /// <param name="pwd"></param>
        /// <param name="exportPwd">If set, the key is written as an encrypted PKCS#8 key (PBES2, AES-256-CBC, PBKDF2 HMAC-SHA256) protected by this password</param>
        /// <returns></returns>
        public static string GetCertKeyPem(byte[] pfxData, string pwd, string exportPwd = null)
        {
            var pkcsStore = new Pkcs12StoreBuilder().Build();
            pkcsStore.Load(new MemoryStream(pfxData), pwd.ToCharArray());

            var keyAlias = pkcsStore.Aliases
                                    .OfType<string>()
                                    .Where(a => pkcsStore.IsKeyEntry(a))
                                    .FirstOrDefault();

            var key = pkcsStore.GetKey(keyAlias).Key;

            using (var writer = new StringWriter())
            {
                if (string.IsNullOrEmpty(exportPwd))
                {
                    if (key is Org.BouncyCastle.Crypto.Parameters.MLDsaPrivateKeyParameters)
                    {
                        var pkcs8 = PrivateKeyInfoFactory.CreatePrivateKeyInfo(key).GetDerEncoded();
                        new PemWriter(writer).WriteObject(new Org.BouncyCastle.Utilities.IO.Pem.PemObject("PRIVATE KEY", pkcs8));
                    }
                    else
                    {
                        new PemWriter(writer).WriteObject(key);
                    }
                }
                else
                {
                    var random = new SecureRandom();
                    var salt = new byte[16];
                    random.NextBytes(salt);

                    var encryptedKey = EncryptedPrivateKeyInfoFactory.CreateEncryptedPrivateKeyInfo(NistObjectIdentifiers.IdAes256Cbc, PkcsObjectIdentifiers.IdHmacWithSha256, exportPwd.ToCharArray(), salt, EncryptedKeyIterationCount, random, key);

                    new PemWriter(writer).WriteObject(new Org.BouncyCastle.Utilities.IO.Pem.PemObject("ENCRYPTED PRIVATE KEY", encryptedKey.GetEncoded()));
                }

                writer.Flush();
                return writer.ToString();
            }
        }

        /// <summary>
        /// Re-encrypt PFX data with a different password
        /// </summary>
        /// <param name="pfxData"></param>
        /// <param name="pwd">current password</param>
        /// <param name="newPwd">password to protect the resulting PFX</param>
        /// <param name="useModernAlgorithms">If true, private keys are encrypted using AES-256 (not supported by Windows Server 2016 and older), otherwise 3DES</param>
        /// <returns></returns>
        public static byte[] GetPfxWithNewPassword(byte[] pfxData, string pwd, string newPwd, bool useModernAlgorithms)
        {
            var builder = new Pkcs12StoreBuilder();

            builder.SetCertAlgorithm(PkcsObjectIdentifiers.PbeWithShaAnd3KeyTripleDesCbc);

            if (useModernAlgorithms)
            {
                builder.SetKeyAlgorithm(NistObjectIdentifiers.IdAes256Cbc, PkcsObjectIdentifiers.IdHmacWithSha256);
            }
            else
            {
                builder.SetKeyAlgorithm(PkcsObjectIdentifiers.PbeWithShaAnd3KeyTripleDesCbc);
            }

            var pkcsStore = builder.Build();

            using (var input = new MemoryStream(pfxData))
            {
                pkcsStore.Load(input, (pwd ?? "").ToCharArray());
            }

            using (var output = new MemoryStream())
            {
                pkcsStore.Save(output, (newPwd ?? "").ToCharArray(), new SecureRandom());
                return output.ToArray();
            }
        }

        /// <summary>
        /// For a given PFX, calculate the Base64Url encoded ARI CertID based on 
        /// base64url(Authority Key Identifier) + "." + base64url(Serial). 
        /// See draft-ietf-acme-ari-03
        /// </summary>
        /// <param name="sourceCert"></param>
        /// <returns>ARI Certificate ID</returns>
        public static string GetARICertIdBase64(X509Certificate2 sourceCert)
        {
            // we use BC for the AKI and Serial because native netfx and dotnet are inconsistent and may returns the serial in reverse
            var cert = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(sourceCert.GetRawCertData());

            return GetARICertIdBase64(cert);
        }

        /// <summary>
        /// The key type of a certificate's public key as a <see cref="Certify.Models.StandardKeyTypes"/> value, e.g. RS256
        /// for RSA 2048 or ECDSA384 for an ECDSA P-384 key. Other RSA key sizes are given as RS256_{size}.
        /// </summary>
        /// <returns>The key type, or null if it is not an RSA or ECDSA key or cannot be read</returns>
        public static string GetKeyType(X509Certificate2 sourceCert)
        {
            try
            {
                var key = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(sourceCert.GetRawCertData()).GetPublicKey();

                if (key is Org.BouncyCastle.Crypto.Parameters.RsaKeyParameters rsa)
                {
                    var size = rsa.Modulus.BitLength;
                    return size == 2048 ? Certify.Models.StandardKeyTypes.RSA256 : $"{Certify.Models.StandardKeyTypes.RSA256}_{size}";
                }

                if (key is Org.BouncyCastle.Crypto.Parameters.ECPublicKeyParameters ec)
                {
                    switch (ec.Parameters.Curve.FieldSize)
                    {
                        case 256:
                            return Certify.Models.StandardKeyTypes.ECDSA256;
                        case 384:
                            return Certify.Models.StandardKeyTypes.ECDSA384;
                        case 521:
                            return Certify.Models.StandardKeyTypes.ECDSA521;
                    }
                }

                if (key is Org.BouncyCastle.Crypto.Parameters.MLDsaPublicKeyParameters mlDsa)
                {
                    if (mlDsa.Parameters == Org.BouncyCastle.Crypto.Parameters.MLDsaParameters.ml_dsa_44)
                    {
                        return Certify.Models.StandardKeyTypes.MLDSA44;
                    }
                    if (mlDsa.Parameters == Org.BouncyCastle.Crypto.Parameters.MLDsaParameters.ml_dsa_65)
                    {
                        return Certify.Models.StandardKeyTypes.MLDSA65;
                    }
                    if (mlDsa.Parameters == Org.BouncyCastle.Crypto.Parameters.MLDsaParameters.ml_dsa_87)
                    {
                        return Certify.Models.StandardKeyTypes.MLDSA87;
                    }
                }
            }
            catch (Exception)
            {
                // an unreadable key has no known type
            }

            return null;
        }

        public static string GetARICertIdBase64(Org.BouncyCastle.X509.X509Certificate cert)
        {
            // https://letsencrypt.org/2024/04/25/guide-to-integrating-ari-into-existing-acme-clients

            try
            {
                var certAKI = AuthorityKeyIdentifier.GetInstance(cert.GetExtensionValue(X509Extensions.AuthorityKeyIdentifier).GetOctets());
                var certAKIbytes = certAKI.KeyIdentifier?.GetOctets();

                var certSerialBytes = cert.SerialNumber.ToByteArray();
                var certId = $"{Certify.Management.Util.ToUrlSafeBase64String(certAKIbytes)}.{Certify.Management.Util.ToUrlSafeBase64String(certSerialBytes)}";

                return certId;
            }
            catch (Exception)
            {
                // if we cannot compute the certId (AKI not present etc), return null
                return null;
            }
        }

        /// <summary>
        /// Decode a PEM string containing certificates and/or keys into key-value pairs for debugging
        /// </summary>
        /// <param name="pem">PEM encoded string</param>
        /// <returns>List of dictionaries representing attributes of each object in the PEM</returns>
        public static System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>> DecodePemToAttributes(string pem)
        {
            var results = new System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>>();

            using (var reader = new StringReader(pem))
            {
                var pemReader = new PemReader(reader);
                object obj;
                while ((obj = pemReader.ReadObject()) != null)
                {
                    var attributes = new System.Collections.Generic.Dictionary<string, object>();

                    if (obj is Org.BouncyCastle.X509.X509Certificate cert)
                    {
                        attributes["type"] = "certificate";
                        attributes["subject"] = cert.SubjectDN.ToString();
                        attributes["issuer"] = cert.IssuerDN.ToString();
                        attributes["serialNumber"] = cert.SerialNumber.ToString();
                        attributes["notBefore"] = cert.NotBefore.ToString("O");
                        attributes["notAfter"] = cert.NotAfter.ToString("O");
                        attributes["signatureAlgorithm"] = cert.SigAlgName;
                        attributes["publicKeyAlgorithm"] = cert.GetPublicKey().GetType().Name;

                        // Extensions
                        var extensions = new System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>>();
                        foreach (var extOid in cert.GetCriticalExtensionOids())
                        {
                            var oid = new Org.BouncyCastle.Asn1.DerObjectIdentifier(extOid);
                            var extDict = new System.Collections.Generic.Dictionary<string, object>
                            {
                                ["oid"] = extOid,
                                ["critical"] = true,
                                ["value"] = System.Convert.ToBase64String(cert.GetExtensionValue(oid).GetOctets())
                            };
                            extensions.Add(extDict);
                        }

                        foreach (var extOid in cert.GetNonCriticalExtensionOids())
                        {
                            var oid = new Org.BouncyCastle.Asn1.DerObjectIdentifier(extOid);
                            var extDict = new System.Collections.Generic.Dictionary<string, object>
                            {
                                ["oid"] = extOid,
                                ["critical"] = false,
                                ["value"] = System.Convert.ToBase64String(cert.GetExtensionValue(oid).GetOctets())
                            };
                            extensions.Add(extDict);
                        }

                        attributes["extensions"] = extensions;
                    }
                    else if (obj is Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair key)
                    {
                        attributes["type"] = "key";
                        attributes["algorithm"] = key.GetType().Name;
                        if (key.Private is Org.BouncyCastle.Crypto.Parameters.RsaKeyParameters rsaKey)
                        {
                            attributes["keyType"] = "RSA";
                            attributes["modulusLength"] = rsaKey.Modulus.BitLength;
                        }
                        else if (key.Private is Org.BouncyCastle.Crypto.Parameters.ECKeyParameters ecKey)
                        {
                            attributes["keyType"] = "EC";
                            attributes["curve"] = ecKey.Parameters.Curve.ToString();
                        }
                        else if (key.Private is Org.BouncyCastle.Crypto.Parameters.DsaKeyParameters dsaKey)
                        {
                            attributes["keyType"] = "DSA";
                            attributes["parameters"] = dsaKey.Parameters.ToString();
                        }
                    }
                    else if (obj is Org.BouncyCastle.Crypto.Parameters.MLDsaPrivateKeyParameters mlDsaKey)
                    {
                        attributes["type"] = "key";
                        attributes["keyType"] = "ML-DSA";
                        attributes["parameters"] = mlDsaKey.Parameters.Name;
                    }
                    else
                    {
                        attributes["type"] = "unknown";
                        attributes["objectType"] = obj.GetType().Name;
                    }

                    results.Add(attributes);
                }
            }

            return results;
        }
    }
}
