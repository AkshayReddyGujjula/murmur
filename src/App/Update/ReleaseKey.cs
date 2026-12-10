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
        internal const string ModulusBase64 = "";
        internal const string ExponentBase64 = "";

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
