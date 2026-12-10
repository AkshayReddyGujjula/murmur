using System;
using System.IO;
using System.Text;

namespace Murmur.App.Models
{
    public sealed class GgufHeader
    {
        private const int MaxMetadataBytes = 64 * 1024 * 1024;
        private const int MaxStringBytes = 1024 * 1024;
        private const int MaxArrayItems = 1000000;
        private const int BufferSize = 16384;
        private const uint StringType = 8;
        private const uint ArrayType = 9;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly int[] ScalarSizes = { 1, 1, 2, 2, 4, 4, 4, 1, 0, 0, 8, 8, 8 };
        private static readonly byte[] KeyArchitecture = Encoding.ASCII.GetBytes("general.architecture");
        private static readonly byte[] KeyName = Encoding.ASCII.GetBytes("general.name");

        public uint Version { get; private set; }
        public ulong TensorCount { get; private set; }
        public string Architecture { get; private set; }
        public string Name { get; private set; }

        public static GgufHeader Read(Stream stream)
        {
            if (stream == null || !stream.CanRead || !stream.CanSeek)
                throw new ArgumentException("A readable, seekable GGUF stream is required.", "stream");

            BufferedReader reader = new BufferedReader(stream);
            try
            {
                if (reader.ReadUInt32() != 0x46554747u) throw new InvalidDataException("Invalid GGUF magic.");
                uint version = reader.ReadUInt32();
                if (version != 2 && version != 3)
                    throw new InvalidDataException("Only little-endian GGUF versions 2 and 3 are supported.");

                var header = new GgufHeader { Version = version, TensorCount = reader.ReadUInt64() };
                ulong count = reader.ReadUInt64();
                if (count > 16384) throw new InvalidDataException("GGUF metadata has too many keys.");
                int itemBudget = MaxArrayItems;
                for (ulong index = 0; index < count; index++)
                {
                    int keyKind = reader.ReadKeyKind(1024);
                    uint type = reader.ReadUInt32();
                    if (keyKind != 0)
                    {
                        string keyName = keyKind == 1 ? "general.architecture" : "general.name";
                        if (type != StringType) throw new InvalidDataException("Expected a GGUF string for " + keyName + ".");
                        if (keyKind == 1 ? header.Architecture != null : header.Name != null)
                            throw new InvalidDataException("Duplicate GGUF metadata: " + keyName + ".");
                        string value = reader.ReadString(4096);
                        if (keyKind == 1) header.Architecture = value;
                        else header.Name = value;
                    }
                    else
                    {
                        SkipValue(ref reader, type, 0, ref itemBudget);
                    }
                }
                if (String.IsNullOrWhiteSpace(header.Architecture))
                    throw new InvalidDataException("GGUF metadata is missing general.architecture.");
                reader.SyncStreamPosition();
                return header;
            }
            catch (EndOfStreamException error) { throw new InvalidDataException("The GGUF header is truncated.", error); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("The GGUF metadata contains invalid UTF-8.", error); }
        }

        private static void SkipValue(ref BufferedReader reader, uint type, int depth, ref int itemBudget)
        {
            int scalarBytes = ScalarBytes(type);
            if (scalarBytes != 0) reader.Skip(scalarBytes);
            else if (type == StringType) reader.Skip(reader.ReadStringLength(MaxStringBytes));
            else
            {
                if (depth >= 8) throw new InvalidDataException("GGUF arrays are nested too deeply.");
                uint element = reader.ReadUInt32();
                int elementBytes = ScalarBytes(element);
                ulong count = reader.ReadUInt64();
                if (count > (ulong)itemBudget) throw new InvalidDataException("GGUF metadata has too many array items.");
                itemBudget -= (int)count;
                if (elementBytes != 0) reader.Skip((long)count * elementBytes);
                else
                {
                    for (ulong index = 0; index < count; index++)
                        SkipValue(ref reader, element, depth + 1, ref itemBudget);
                }
            }
        }

        private static int ScalarBytes(uint type)
        {
            if (type >= ScalarSizes.Length) throw new InvalidDataException("Unsupported GGUF metadata type.");
            return ScalarSizes[type];
        }

        // Buffered little-endian reader that skips within its read buffer without issuing
        // per-item FileStream.Seek syscalls (critical for 32k+ token GGUF string arrays).
        private struct BufferedReader
        {
            private readonly Stream stream;
            private readonly long end;
            private readonly byte[] buffer;
            private long logicalPos;
            private int bufPos;
            private int bufLen;

            internal BufferedReader(Stream stream)
            {
                this.stream = stream;
                logicalPos = stream.Position;
                end = logicalPos + Math.Min(MaxMetadataBytes, stream.Length - logicalPos);
                buffer = new byte[BufferSize];
                bufPos = 0;
                bufLen = 0;
            }

            internal void SyncStreamPosition()
            {
                if (bufPos < bufLen)
                {
                    stream.Position = logicalPos;
                    bufPos = 0;
                    bufLen = 0;
                }
            }

            private void RequireBytes(long count)
            {
                if (count > end - logicalPos)
                    throw new InvalidDataException("The GGUF metadata is truncated or exceeds its size limit.");
            }

            private void EnsureBuffered(int count)
            {
                RequireBytes(count);
                int avail = bufLen - bufPos;
                if (avail >= count) return;
                if (avail > 0) Buffer.BlockCopy(buffer, bufPos, buffer, 0, avail);
                bufPos = 0;
                bufLen = avail;
                while (bufLen < count)
                {
                    int toRead = (int)Math.Min(buffer.Length - bufLen, end - (logicalPos + bufLen - avail));
                    if (toRead <= 0) throw new EndOfStreamException();
                    int read = stream.Read(buffer, bufLen, toRead);
                    if (read == 0) throw new EndOfStreamException();
                    bufLen += read;
                }
            }

            internal uint ReadUInt32()
            {
                EnsureBuffered(4);
                int p = bufPos;
                uint value = (uint)buffer[p]
                    | ((uint)buffer[p + 1] << 8)
                    | ((uint)buffer[p + 2] << 16)
                    | ((uint)buffer[p + 3] << 24);
                bufPos = p + 4;
                logicalPos += 4;
                return value;
            }

            internal ulong ReadUInt64()
            {
                EnsureBuffered(8);
                int p = bufPos;
                uint lo = (uint)buffer[p]
                    | ((uint)buffer[p + 1] << 8)
                    | ((uint)buffer[p + 2] << 16)
                    | ((uint)buffer[p + 3] << 24);
                uint hi = (uint)buffer[p + 4]
                    | ((uint)buffer[p + 5] << 8)
                    | ((uint)buffer[p + 6] << 16)
                    | ((uint)buffer[p + 7] << 24);
                bufPos = p + 8;
                logicalPos += 8;
                return lo | ((ulong)hi << 32);
            }

            internal int ReadStringLength(int maxBytes)
            {
                ulong length = ReadUInt64();
                if (length > (ulong)maxBytes) throw new InvalidDataException("A GGUF metadata string exceeds the size limit.");
                return (int)length;
            }

            // Returns 1 for "general.architecture", 2 for "general.name", 0 for any other valid UTF-8 key.
            internal int ReadKeyKind(int maxBytes)
            {
                int length = ReadStringLength(maxBytes);
                EnsureBuffered(length);
                int p = bufPos;
                bufPos = p + length;
                logicalPos += length;

                bool allAscii = true;
                for (int i = 0; i < length; i++)
                {
                    if (buffer[p + i] >= 0x80) { allAscii = false; break; }
                }
                if (!allAscii)
                {
                    // Validate UTF-8 even for skipped keys to preserve exact validation semantics.
                    Utf8.GetCharCount(buffer, p, length);
                    return 0;
                }
                if (length == KeyArchitecture.Length && BytesEqual(buffer, p, KeyArchitecture)) return 1;
                if (length == KeyName.Length && BytesEqual(buffer, p, KeyName)) return 2;
                return 0;
            }

            internal string ReadString(int maxBytes)
            {
                int length = ReadStringLength(maxBytes);
                EnsureBuffered(length);
                string value = Utf8.GetString(buffer, bufPos, length);
                bufPos += length;
                logicalPos += length;
                return value;
            }

            internal void Skip(long count)
            {
                if (count == 0) return;
                RequireBytes(count);
                int avail = bufLen - bufPos;
                if (count <= avail)
                {
                    bufPos += (int)count;
                    logicalPos += count;
                    return;
                }
                long seekForward = count - avail;
                bufPos = 0;
                bufLen = 0;
                logicalPos += count;
                stream.Seek(seekForward, SeekOrigin.Current);
            }

            private static bool BytesEqual(byte[] buf, int offset, byte[] expected)
            {
                for (int i = 0; i < expected.Length; i++)
                    if (buf[offset + i] != expected[i]) return false;
                return true;
            }
        }
    }
}
