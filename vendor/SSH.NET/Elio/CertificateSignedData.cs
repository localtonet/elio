#nullable enable
using System;

namespace Renci.SshNet.Security
{
    /// <summary>
    /// What a certificate authority put its signature on. SSH.NET has it for its own look at a certificate's
    /// signature and keeps it to itself; this hands it to the application, which verifies that signature itself,
    /// with the key of an authority its user trusts and not with whatever key the certificate names.
    /// </summary>
    public static class CertificateSignedData
    {
        /// <summary>
        /// The bytes of <paramref name="certificate"/> its authority signed: all of it from the first byte up to
        /// and including the authority's key, which is everything but the signature itself.
        /// </summary>
        public static byte[] Of(Certificate certificate)
        {
            ArgumentNullException.ThrowIfNull(certificate);

            return certificate.BytesForSignature;
        }
    }
}
