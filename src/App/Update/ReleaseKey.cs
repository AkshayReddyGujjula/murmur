using System;
using System.Security.Cryptography;

namespace Murmur.App.Update
{
    // ======================================================================================
    // RELEASE PUBLIC KEY: the single place the update signing key lives in the app.
    // Run `node scripts/release-key.mjs` once and paste the two printed values below.
    // While these are empty, every update install fails closed ("updates not configured").
    // scripts/publish-release.mjs reads these two constants to check release signatures.
    // ======================================================================================
    internal static class ReleaseKey
    {
        internal const string ModulusBase64 = "o9T6GBebF/CGeLsShukmxGZHfb4d5tI2r6p3alNGbfLBV69KM4DkxF1TxIf7U+vIZRR3NLr09YQdX3np8O3sdKIGhaznB/23UlbujQDOuKk0e1DSSPI8ffEHtBBSv1M59jIvCpRgzl7u2WRwOO/6gEM7Ue+f2eMju2SXFrNscz4+dNW0yo2RD2rwonjv93h+hlBCWUP/H7302jbf9QqmqvXe/azULZn7pbpTeeW92MV70RDgvS7lDKUhnVFw3J/IA2XgEvqXB7JIMGJF3yXnlORSCmSqtT1B2lI3ruGNtZ5E+5VuAc5PU3YxsCmTEWG6B93G2n5iu9JJVYgqfLBO2kdrRactc6CPgR25/Jv4/JBafYqIMY290aBEu+eCp2C1NMklqQFcPIKk9mQ8agRHx5ojVDNITLyVO+AcDjP16lvJMOGnkDIq2cngfuCwb5mBcg/si4Sm+rzIg0E/oYokZUbtbunuISU17FP1+kZ4ewWjxCoqW/9eNiCCGBgIA0qp";
        internal const string ExponentBase64 = "AQAB";

        internal static bool IsConfigured
        {
            get { RSAParameters key; return TryCreate(ModulusBase64, ExponentBase64, out key); }
        }

        // Null when the key is the placeholder or malformed.
        internal static RSAParameters? Parameters()
        {
            RSAParameters key;
            return TryCreate(ModulusBase64, ExponentBase64, out key) ? key : (RSAParameters?)null;
        }

        // RSA with at least a 3072-bit modulus and exponent 65537.
        internal static bool TryCreate(string modulusBase64, string exponentBase64, out RSAParameters key)
        {
            key = new RSAParameters();
            if (String.IsNullOrEmpty(modulusBase64) || String.IsNullOrEmpty(exponentBase64)) return false;
            byte[] modulus, exponent;
            try
            {
                modulus = Convert.FromBase64String(modulusBase64);
                exponent = Convert.FromBase64String(exponentBase64);
            }
            catch (FormatException) { return false; }
            if (modulus.Length > 0 && modulus[0] == 0)
            {
                byte[] trimmed = new byte[modulus.Length - 1];
                Array.Copy(modulus, 1, trimmed, 0, trimmed.Length);
                modulus = trimmed;
            }
            if (modulus.Length < 384 || (modulus[0] & 0x80) == 0) return false;
            if (exponent.Length != 3 || exponent[0] != 1 || exponent[1] != 0 || exponent[2] != 1) return false;
            key.Modulus = modulus;
            key.Exponent = exponent;
            return true;
        }
    }
}
