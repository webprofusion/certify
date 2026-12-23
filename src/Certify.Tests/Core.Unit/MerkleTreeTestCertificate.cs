using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Certify.Core.Tests
{
    /// <summary>
    /// Creates certificates which have the Merkle Tree Certificate signature algorithm, with a placeholder for the proof
    /// </summary>
    internal static class MerkleTreeTestCertificate
    {
        /// <summary>
        /// Trust anchor ID of the test CA (32473.1), as used in the examples of draft-ietf-tls-trust-anchor-ids
        /// </summary>
        public static readonly byte[] CaId = Convert.FromHexString("81FD5901");

        public const int LogNumber = 8;

        // read once, so that both forms of a certificate have the same dates
        private static readonly DateTimeOffset _today = new(DateTime.UtcNow.Date, TimeSpan.Zero);

        private class PlaceholderProof(byte fill = 0) : X509SignatureGenerator
        {
            // SEQUENCE { OID 1.3.6.1.5.5.7.6.67 }
            public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm) => Convert.FromHexString("300A06082B06010505070643");

            public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm)
            {
                var proof = new byte[64];
                Array.Fill(proof, fill);
                return proof;
            }

            protected override PublicKey BuildPublicKey() => throw new NotSupportedException();
        }

        public static byte[] CreatePfx(string hostname, string password)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={hostname}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            using var cert = request.Create(new X500DistinguishedName("CN=Test MTC Log"), new PlaceholderProof(), DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(6), Guid.NewGuid().ToByteArray());
            using var certWithKey = cert.CopyWithPrivateKey(key);

            return certWithKey.Export(X509ContentType.Pfx, password);
        }

        /// <summary>
        /// Issue a certificate from the test CA. The two forms of a certificate have the same details other than the proof
        /// </summary>
        /// <param name="request">the subject and key</param>
        /// <param name="proof">content of the placeholder proof</param>
        /// <param name="logIndex">log entry index, which determines the serial number</param>
        public static X509Certificate2 Issue(CertificateRequest request, byte proof, long logIndex = 5)
        {
            // SEQUENCE { SET { SEQUENCE { OID 1.3.6.1.5.5.7.25.3, RELATIVE-OID } } }
            var issuer = new X500DistinguishedName([0x30, 0x14, 0x31, 0x12, 0x30, 0x10, 0x06, 0x08, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x07, 0x19, 0x03, 0x0D, 0x04, .. CaId]);

            var serial = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(serial, ((long)LogNumber << 48) | logIndex);

            return request.Create(issuer, new PlaceholderProof(proof), _today.AddDays(-1), _today.AddDays(6), serial);
        }

        /// <summary>
        /// PEM encoded certificate properties holding the given trust anchor ID
        /// </summary>
        public static string CreateProperties(params byte[] trustAnchorId)
        {
            byte[] list = [0, (byte)(trustAnchorId.Length + 4), 0, 0, 0, (byte)trustAnchorId.Length, .. trustAnchorId];

            return PemEncoding.WriteString("CERTIFICATE PROPERTIES", list);
        }
    }
}
