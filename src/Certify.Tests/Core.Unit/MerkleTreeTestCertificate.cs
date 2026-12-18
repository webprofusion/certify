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
        private class PlaceholderProof : X509SignatureGenerator
        {
            // SEQUENCE { OID 1.3.6.1.5.5.7.6.67 }
            public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm) => Convert.FromHexString("300A06082B06010505070643");

            public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm) => new byte[64];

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
    }
}
