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
        internal const string ModulusBase64 = "yWIqnwQdmNqgnoKE5HvUpsAix4GLjvQn9sitjTTuwyfBbUwW28yaasSCIC5/+hg27wBQPIldm8ArvCZJRhAblhjh8PSWw6SKm5BiGIUyEeOBNSls43qUjqolATKKebGX9sSHfYUf1nahd+B9rQvzxkg4dqDZMIDgGCJjNg4hfv3ajLwkAsI1fWh2/iRCt6JK3STatPQHLmCG0xEuawPN6ZBDqoZZwf4O9SIoqVzW85vF4PE6dvWX6CrUDj9ffgFPry8o63b66w11hUco7xklLYC209tGXK53gUcUtf+g/bfamqNyh17F7a5vXurQR7kdU5R4MsdOv6uz45Sdqnuc6Pfev/b4DS7MQHTv4oPb3rwTXNbPt1qHOKuSpFRI/zrgXnCOQA0Yfrhn+VDjJI8SPafVWB6Ch2h2knfu+vt/j8MBqVh8mQyZh/9Q0uySZCsOGzB/l4Emuh40pfWoV9qwFb4+Cr/Xf7JjuUQHuDi6fwBw5MRaR0zQJY+6TFPQfhlF";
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
