using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;

namespace Certify.Shared.Core.Utils.PKI
{
    /// <summary>
    /// Handling for the two forms of a Merkle Tree Certificate: standalone, and the smaller landmark-relative form which
    /// only clients with up to date landmarks can use. See draft-ietf-plants-merkle-tree-certs-09 and
    /// draft-ietf-tls-trust-anchor-ids-08.
    /// </summary>
    public static class MerkleTreeCertificates
    {
        // an empty CertificatePropertyList, for a certification path the CA supplied no properties for
        private const string EmptyProperties = "-----BEGIN CERTIFICATE PROPERTIES-----\nAAA=\n-----END CERTIFICATE PROPERTIES-----";

        // id-rdna-trustAnchorID
        private const string TrustAnchorIdAttributeOid = "1.3.6.1.5.5.7.25.3";

        private const int TrustAnchorIdPropertyType = 0;

        // the serial number is (log number << 48) | log entry index
        private const int SerialLogNumberShift = 48;

        // {caID landmarks(1) logNumber landmarkNumber}
        private const byte LandmarksArc = 1;

        /// <summary>
        /// The PEM credential list stored alongside the PFX of a Merkle Tree Certificate. It holds the certification paths a
        /// TLS server can choose between, each with its certificate properties, and no private key.
        /// </summary>
        /// <returns>The path, or null if the certificate is not stored as a PFX</returns>
        public static string GetCredentialListPath(string certificatePath)
        {
            return string.Equals(Path.GetExtension(certificatePath), ".pfx", StringComparison.OrdinalIgnoreCase)
                ? Path.ChangeExtension(certificatePath, ".pem")
                : null;
        }

        /// <summary>
        /// Format a certification path as an entry of a PEM credential list
        /// </summary>
        /// <param name="properties">PEM encoded certificate properties, if any</param>
        /// <param name="certificates">PEM encoded certificates, starting with the end entity certificate</param>
        public static string FormatCredential(string properties, IEnumerable<string> certificates)
        {
            var blocks = new[] { string.IsNullOrWhiteSpace(properties) ? EmptyProperties : properties }.Concat(certificates);

            return string.Concat(blocks.Select(b => b.Trim().Replace("\r\n", "\n") + "\n"));
        }

        /// <summary>
        /// Check a certificate offered as the landmark-relative form of a standalone Merkle Tree Certificate. This confirms
        /// it is the same issuance and that a TLS server can tell when to use it. The inclusion proof is not verified: that
        /// needs trusted landmarks, which only the clients have.
        /// </summary>
        /// <param name="standalone">PEM encoded standalone certificate</param>
        /// <param name="candidate">PEM encoded landmark-relative certificate</param>
        /// <param name="candidateProperties">PEM encoded certificate properties of the candidate</param>
        /// <returns>The reason the certificate can't be used, or null if it can</returns>
        public static string GetLandmarkRelativeProblem(string standalone, string candidate, string candidateProperties)
        {
            try
            {
                var standaloneCert = X509CertificateStructure.GetInstance(DecodePem(standalone));
                var candidateCert = X509CertificateStructure.GetInstance(DecodePem(candidate));

                // both forms have the same TBSCertificate, only the proof in place of the signature differs
                if (!candidateCert.TbsCertificate.GetDerEncoded().SequenceEqual(standaloneCert.TbsCertificate.GetDerEncoded())
                    || !candidateCert.SignatureAlgorithm.Equals(standaloneCert.SignatureAlgorithm))
                {
                    return "it is not the same certificate as the one issued for the order";
                }

                var trustAnchorId = string.IsNullOrWhiteSpace(candidateProperties) ? null : GetTrustAnchorId(DecodePem(candidateProperties));
                if (trustAnchorId == null)
                {
                    return "the CA did not supply a trust anchor ID for it, so a server could not tell which clients can use it";
                }

                var logNumber = standaloneCert.SerialNumber.PositiveValue.ShiftRight(SerialLogNumberShift).LongValueExact;
                var expectedPrefix = GetIssuerTrustAnchorId(standaloneCert)
                    .Concat(new[] { LandmarksArc })
                    .Concat(EncodeArc(logNumber))
                    .ToArray();

                if (!trustAnchorId.Take(expectedPrefix.Length).SequenceEqual(expectedPrefix)
                    || !IsSingleArc(trustAnchorId.Skip(expectedPrefix.Length).ToArray()))
                {
                    return "its trust anchor ID is not a landmark of the log which issued it";
                }

                return null;
            }
            catch (Exception exp)
            {
                return $"it could not be read: {exp.Message}";
            }
        }

        private static byte[] DecodePem(string pem)
        {
            using var reader = new Org.BouncyCastle.Utilities.IO.Pem.PemReader(new StringReader(pem));

            return reader.ReadPemObject()?.Content ?? throw new FormatException("no PEM content found");
        }

        /// <summary>
        /// Read the trust anchor ID from a CertificatePropertyList, a list of (uint16 type, uint16 length, data) in type
        /// order preceded by its uint16 length
        /// </summary>
        /// <returns>The binary representation of the ID, or null if the list has none</returns>
        private static byte[] GetTrustAnchorId(byte[] propertyList)
        {
            var offset = 0;

            int ReadUInt16()
            {
                if (offset + 2 > propertyList.Length)
                {
                    throw new FormatException("the certificate properties are truncated");
                }

                var value = (propertyList[offset] << 8) | propertyList[offset + 1];
                offset += 2;
                return value;
            }

            if (ReadUInt16() != propertyList.Length - 2)
            {
                throw new FormatException("the certificate properties have an invalid length");
            }

            byte[] trustAnchorId = null;
            var previousType = -1;

            while (offset < propertyList.Length)
            {
                var type = ReadUInt16();
                var length = ReadUInt16();

                if (type <= previousType || offset + length > propertyList.Length)
                {
                    throw new FormatException("the certificate properties are invalid");
                }

                if (type == TrustAnchorIdPropertyType)
                {
                    trustAnchorId = propertyList.Skip(offset).Take(length).ToArray();
                }

                previousType = type;
                offset += length;
            }

            return trustAnchorId;
        }

        /// <summary>
        /// Read the CA ID from an issuer name, which has a single attribute holding it as a RELATIVE-OID
        /// </summary>
        private static byte[] GetIssuerTrustAnchorId(X509CertificateStructure certificate)
        {
            var relativeNames = Asn1Sequence.GetInstance(certificate.Issuer.ToAsn1Object());

            if (relativeNames.Count == 1 && Asn1Set.GetInstance(relativeNames[0]) is { Count: 1 } attributes)
            {
                var attribute = Asn1Sequence.GetInstance(attributes[0]);

                if (attribute.Count == 2
                    && DerObjectIdentifier.GetInstance(attribute[0]).Id == TrustAnchorIdAttributeOid
                    && attribute[1] is Asn1RelativeOid id)
                {
                    // a trust anchor ID is at most 32 bytes, so the tag and length before the content are one byte each
                    return id.GetDerEncoded().Skip(2).ToArray();
                }
            }

            throw new FormatException("the issuer is not a trust anchor ID");
        }

        private static byte[] EncodeArc(long value)
        {
            var encoded = new List<byte> { (byte)(value & 0x7f) };

            while ((value >>= 7) > 0)
            {
                encoded.Insert(0, (byte)((value & 0x7f) | 0x80));
            }

            return encoded.ToArray();
        }

        private static bool IsSingleArc(byte[] encoded)
        {
            return encoded.Length > 0
                && encoded[0] != 0x80
                && encoded.Take(encoded.Length - 1).All(b => (b & 0x80) != 0)
                && (encoded[encoded.Length - 1] & 0x80) == 0;
        }
    }
}
