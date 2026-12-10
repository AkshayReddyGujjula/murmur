using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace Murmur.App.Models
{
    // Only the subset needed for a native runtime release: ustar files, directories and
    // local PAX metadata. The caller supplies a private, empty staging directory.
    internal static class RuntimeArchive
    {
        internal const long MaxExtractedBytes = 64L * 1024 * 1024;
        private const int BlockSize = 512;
        private const int MaxHeaders = 256;
        private const int MaxPaxBytes = 16 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static void Extract(Stream compressed, string stage, CancellationToken cancellation)
        {
            try
            {
                using (var tar = new GZipStream(compressed, CompressionMode.Decompress, true))
                    ReadTar(tar, stage, cancellation);
            }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException("The runtime archive contains invalid UTF-8.", error);
            }
        }

        private static void ReadTar(Stream tar, string stage, CancellationToken cancellation)
        {
            ModelPaths.CheckPath(stage);
            var block = new byte[BlockSize];
            var buffer = new byte[ModelPaths.BufferSize];
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Pax pending = null;
            long extracted = 0;
            for (int index = 0; ; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                ReadExact(tar, block, BlockSize);
                if (Zero(block, BlockSize))
                {
                    ReadEnd(tar, block, pending, cancellation);
                    return;
                }
                if (index >= MaxHeaders) throw new InvalidDataException("Too many runtime archive entries.");
                CheckHeader(block);
                long size = Octal(block, 124, 12);
                int type = block[156];
                if (type == 'x')
                {
                    if (pending != null || size <= 0 || size > MaxPaxBytes)
                        throw new InvalidDataException("Invalid runtime archive PAX header.");
                    pending = ReadPax(tar, (int)size);
                    SkipPadding(tar, block, size);
                    continue;
                }
                if (type != 0 && type != '0' && type != '5')
                    throw new InvalidDataException("Unsupported runtime archive entry type.");
                bool directory = type == '5';
                string name = pending == null ? null : pending.Path;
                if (name == null)
                {
                    string prefix = Field(block, 345, 155);
                    name = Field(block, 0, 100);
                    if (prefix.Length > 0) name = prefix + "/" + name;
                }
                if (pending != null && pending.Size.HasValue) size = pending.Size.Value;
                pending = null;
                if (size > MaxExtractedBytes - extracted || (directory && size != 0))
                    throw new InvalidDataException("The runtime archive exceeds its size limit or has invalid directory data.");

                string path = Target(stage, name, directory);
                if (!paths.Add(path)) throw new InvalidDataException("Duplicate runtime archive path.");
                ModelPaths.CheckPath(path);
                if (directory) Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (FileStream file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        Copy(tar, file, buffer, size, cancellation);
                }
                extracted += size;
                SkipPadding(tar, block, size);
            }
        }

        private static string Target(string stage, string name, bool directory)
        {
            if (directory && name.EndsWith("/", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 1);
            if (name.Length == 0 || name.Length > 220 || name.IndexOf('\\') >= 0)
                throw new InvalidDataException("Invalid runtime archive path.");
            string target = stage;
            foreach (string part in name.Split('/'))
            {
                if (!ModelCatalog.IsSafeFileName(part))
                    throw new InvalidDataException("Invalid runtime archive path.");
                target = Path.Combine(target, part);
            }
            return target;
        }

        private static void CheckHeader(byte[] block)
        {
            if (Field(block, 257, 6) != "ustar" || Field(block, 263, 2) != "00")
                throw new InvalidDataException("The runtime archive is not ustar or PAX.");
            int sum = 0;
            for (int i = 0; i < block.Length; i++)
                sum += i >= 148 && i < 156 ? 32 : block[i];
            if (sum != Octal(block, 148, 8))
                throw new InvalidDataException("Invalid runtime archive header checksum.");
        }

        private static long Octal(byte[] block, int start, int count)
        {
            int end = start + count;
            while (start < end && block[start] == ' ') start++;
            long value = 0;
            while (start < end && block[start] >= '0' && block[start] <= '7')
                value = value * 8 + (block[start++] - '0');
            while (start < end)
                if (block[start] != 0 && block[start] != ' ')
                    throw new InvalidDataException("Invalid runtime archive number.");
                else start++;
            return value;
        }

        private static string Field(byte[] block, int start, int count)
        {
            int end = Array.IndexOf(block, (byte)0, start, count);
            return Utf8.GetString(block, start, end < 0 ? count : end - start);
        }

        private sealed class Pax
        {
            internal string Path;
            internal long? Size;
        }

        private static Pax ReadPax(Stream tar, int size)
        {
            var bytes = new byte[size];
            ReadExact(tar, bytes, size);
            var pax = new Pax();
            for (int start = 0; start < size;)
            {
                int space = Array.IndexOf(bytes, (byte)' ', start);
                int length;
                if (space < 0 || !Int32.TryParse(Encoding.ASCII.GetString(bytes, start, space - start),
                    NumberStyles.None, CultureInfo.InvariantCulture, out length)
                    || length <= space - start + 2 || length > size - start || bytes[start + length - 1] != '\n')
                    throw new InvalidDataException("Invalid runtime archive PAX record.");
                string record = Utf8.GetString(bytes, space + 1, start + length - space - 2);
                int equals = record.IndexOf('=');
                if (equals <= 0) throw new InvalidDataException("Invalid runtime archive PAX record.");
                string value = record.Substring(equals + 1);
                switch (record.Substring(0, equals))
                {
                    case "path":
                        if (pax.Path != null) throw new InvalidDataException("Duplicate PAX path.");
                        pax.Path = value;
                        break;
                    case "size":
                        long fileSize;
                        if (pax.Size.HasValue || !Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out fileSize))
                            throw new InvalidDataException("Invalid PAX size.");
                        pax.Size = fileSize;
                        break;
                    case "mtime": case "atime": case "ctime": case "uid": case "gid": case "uname": case "gname":
                    case "comment":
                        break;
                    default:
                        throw new InvalidDataException("Unsupported runtime archive PAX metadata.");
                }
                start += length;
            }
            return pax;
        }

        private static void Copy(Stream tar, Stream file, byte[] buffer, long bytes, CancellationToken cancellation)
        {
            while (bytes > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                int count = (int)Math.Min(bytes, buffer.Length);
                ReadExact(tar, buffer, count);
                file.Write(buffer, 0, count);
                bytes -= count;
            }
        }

        private static void SkipPadding(Stream tar, byte[] block, long size)
        {
            int padding = (int)((BlockSize - size % BlockSize) % BlockSize);
            ReadExact(tar, block, padding);
            if (!Zero(block, padding)) throw new InvalidDataException("Invalid runtime archive padding.");
        }

        private static void ReadEnd(Stream tar, byte[] block, Pax pending, CancellationToken cancellation)
        {
            ReadExact(tar, block, BlockSize);
            if (pending != null || !Zero(block, BlockSize)) throw new InvalidDataException("Invalid runtime archive end.");
            int total = 0;
            int read;
            while ((read = tar.Read(block, 0, block.Length)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                total += read;
                if (total > 64 * 1024 || !Zero(block, read)) throw new InvalidDataException("Unexpected runtime archive trailing data.");
            }
        }

        private static bool Zero(byte[] block, int count)
        {
            for (int i = 0; i < count; i++)
                if (block[i] != 0) return false;
            return true;
        }

        private static void ReadExact(Stream tar, byte[] bytes, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = tar.Read(bytes, offset, count - offset);
                if (read == 0) throw new InvalidDataException("The runtime archive is truncated.");
                offset += read;
            }
        }
    }
}
