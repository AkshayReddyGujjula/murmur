using System;
using System.Globalization;

namespace Murmur.App.Update
{
    // SemVer 2.0.0: MAJOR.MINOR.PATCH[-prerelease][+build]. Build metadata is accepted and ignored
    // for ordering. A release (no prerelease) orders above any prerelease of the same version.
    public sealed class SemanticVersion : IComparable<SemanticVersion>
    {
        private readonly string[] _pre;

        private SemanticVersion(int major, int minor, int patch, string[] pre)
        {
            Major = major; Minor = minor; Patch = patch; _pre = pre;
        }

        public int Major { get; private set; }
        public int Minor { get; private set; }
        public int Patch { get; private set; }
        public bool IsPrerelease { get { return _pre.Length > 0; } }

        public static SemanticVersion Parse(string text)
        {
            SemanticVersion version;
            if (!TryParse(text, out version)) throw new FormatException("Not a semantic version.");
            return version;
        }

        // Strict: no leading "v", no whitespace, no leading zeros in numeric parts.
        public static bool TryParse(string text, out SemanticVersion version)
        {
            version = null;
            if (String.IsNullOrEmpty(text) || text.Length > 128) return false;
            string core = text;
            int plus = core.IndexOf('+');
            if (plus >= 0)
            {
                if (!ValidIdentifiers(core.Substring(plus + 1), false)) return false;
                core = core.Substring(0, plus);
            }
            string[] pre = new string[0];
            int dash = core.IndexOf('-');
            if (dash >= 0)
            {
                string tail = core.Substring(dash + 1);
                if (!ValidIdentifiers(tail, true)) return false;
                pre = tail.Split('.');
                core = core.Substring(0, dash);
            }
            string[] parts = core.Split('.');
            if (parts.Length != 3) return false;
            int[] numbers = new int[3];
            for (int i = 0; i < 3; i++)
                if (!TryNumber(parts[i], out numbers[i])) return false;
            version = new SemanticVersion(numbers[0], numbers[1], numbers[2], pre);
            return true;
        }

        // A release tag is "v" + version, e.g. v0.2.0.
        public static bool TryParseTag(string tag, out SemanticVersion version)
        {
            version = null;
            return tag != null && tag.Length > 1 && tag[0] == 'v' && TryParse(tag.Substring(1), out version);
        }

        private static bool TryNumber(string part, out int value)
        {
            value = 0;
            if (part.Length == 0 || part.Length > 9) return false;
            if (part.Length > 1 && part[0] == '0') return false;
            foreach (char c in part) if (c < '0' || c > '9') return false;
            value = Int32.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
            return true;
        }

        private static bool ValidIdentifiers(string text, bool prerelease)
        {
            if (text.Length == 0) return false;
            foreach (string id in text.Split('.'))
            {
                if (id.Length == 0) return false;
                bool numeric = true;
                foreach (char c in id)
                {
                    bool digit = c >= '0' && c <= '9';
                    if (!digit && !(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && c != '-') return false;
                    if (!digit) numeric = false;
                }
                if (prerelease && numeric && id.Length > 1 && id[0] == '0') return false;
            }
            return true;
        }

        public int CompareTo(SemanticVersion other)
        {
            if (other == null) return 1;
            int c = Major.CompareTo(other.Major);
            if (c == 0) c = Minor.CompareTo(other.Minor);
            if (c == 0) c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;
            if (_pre.Length == 0) return other._pre.Length == 0 ? 0 : 1;
            if (other._pre.Length == 0) return -1;
            for (int i = 0; i < _pre.Length && i < other._pre.Length; i++)
            {
                c = ComparePart(_pre[i], other._pre[i]);
                if (c != 0) return c;
            }
            return _pre.Length.CompareTo(other._pre.Length);
        }

        private static int ComparePart(string a, string b)
        {
            bool na = IsNumeric(a), nb = IsNumeric(b);
            if (na && nb)
            {
                // Numeric identifiers have no leading zeros, so length then ordinal orders them.
                int c = a.Length.CompareTo(b.Length);
                return c != 0 ? c : String.CompareOrdinal(a, b);
            }
            if (na) return -1;
            if (nb) return 1;
            return Math.Sign(String.CompareOrdinal(a, b));
        }

        private static bool IsNumeric(string s)
        {
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }

        public override string ToString()
        {
            string core = Major + "." + Minor + "." + Patch;
            return _pre.Length == 0 ? core : core + "-" + String.Join(".", _pre);
        }

        public override bool Equals(object obj)
        {
            SemanticVersion other = obj as SemanticVersion;
            return other != null && CompareTo(other) == 0;
        }

        public override int GetHashCode()
        {
            return ToString().GetHashCode();
        }
    }
}
