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
        private const uint StringType = 8;
        private const uint ArrayType = 9;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly int[] ScalarSizes = { 1, 1, 2, 2, 4, 4, 4, 1, 0, 0, 8, 8, 8 };

        public uint Version { get; private set; }
        public ulong TensorCount { get; private set; }
        public string Architecture { get; private set; }
        public string Name { get; private set; }

        public static GgufHeader Read(Stream stream)
        {
            if (stream == null || !stream.CanRead || !stream.CanSeek)
                throw new ArgumentException("A readable, seekable GGUF stream is required.", "stream");

            try
            {
                long end = stream.Position + Math.Min(MaxMetadataBytes, stream.Length - stream.Position);
                using (var reader = new BinaryReader(stream, Utf8, true))
                {
                    if (reader.ReadUInt32() != 0x46554747) throw new InvalidDataException("Invalid GGUF magic.");
                    uint version = reader.ReadUInt32();
                    if (version != 2 && version != 3)
                        throw new InvalidDataException("Only little-endian GGUF versions 2 and 3 are supported.");

                    var header = new GgufHeader { Version = version, TensorCount = reader.ReadUInt64() };
                    ulong count = reader.ReadUInt64();
                    if (count > 16384) throw new InvalidDataException("GGUF metadata has too many keys.");
                    int itemBudget = MaxArrayItems;
                    for (ulong index = 0; index < count; index++)
                    {
                        string key = ReadString(reader, end, 1024);
                        RequireBytes(reader, end, 4);
                        uint type = reader.ReadUInt32();
                        if (key == "general.architecture" || key == "general.name")
                        {
                            if (type != StringType) throw new InvalidDataException("Expected a GGUF string for " + key + ".");
                            if (key == "general.architecture" ? header.Architecture != null : header.Name != null)
                                throw new InvalidDataException("Duplicate GGUF metadata: " + key + ".");
                            string value = ReadString(reader, end, 4096);
                            if (key == "general.architecture") header.Architecture = value;
                            else header.Name = value;
                        }
                        else SkipValue(reader, end, type, 0, ref itemBudget);
                    }
                    if (String.IsNullOrWhiteSpace(header.Architecture))
                        throw new InvalidDataException("GGUF metadata is missing general.architecture.");
                    return header;
                }
            }
            catch (EndOfStreamException error) { throw new InvalidDataException("The GGUF header is truncated.", error); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("The GGUF metadata contains invalid UTF-8.", error); }
        }

        private static void SkipValue(BinaryReader reader, long end, uint type, int depth, ref int itemBudget)
        {
            int scalarBytes = ScalarBytes(type);
            if (scalarBytes != 0) Skip(reader, end, scalarBytes);
            else if (type == StringType) Skip(reader, end, StringLength(reader, end, MaxStringBytes));
            else
            {
                if (depth >= 8) throw new InvalidDataException("GGUF arrays are nested too deeply.");
                RequireBytes(reader, end, 12);
                uint element = reader.ReadUInt32();
                int elementBytes = ScalarBytes(element);
                ulong count = reader.ReadUInt64();
                if (count > (ulong)itemBudget) throw new InvalidDataException("GGUF metadata has too many array items.");
                itemBudget -= (int)count;
                if (elementBytes != 0) Skip(reader, end, (long)count * elementBytes);
                else
                {
                    for (ulong index = 0; index < count; index++)
                        SkipValue(reader, end, element, depth + 1, ref itemBudget);
                }
            }
        }

        private static int ScalarBytes(uint type)
        {
            if (type >= ScalarSizes.Length) throw new InvalidDataException("Unsupported GGUF metadata type.");
            return ScalarSizes[type];
        }

        private static string ReadString(BinaryReader reader, long end, int maxBytes)
        {
            int length = StringLength(reader, end, maxBytes);
            RequireBytes(reader, end, length);
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }

        private static int StringLength(BinaryReader reader, long end, int maxBytes)
        {
            RequireBytes(reader, end, 8);
            ulong length = reader.ReadUInt64();
            if (length > (ulong)maxBytes) throw new InvalidDataException("A GGUF metadata string exceeds the size limit.");
            return (int)length;
        }

        private static void Skip(BinaryReader reader, long end, long count)
        {
            RequireBytes(reader, end, count);
            reader.BaseStream.Seek(count, SeekOrigin.Current);
        }

        private static void RequireBytes(BinaryReader reader, long end, long count)
        {
            if (count > end - reader.BaseStream.Position)
                throw new InvalidDataException("The GGUF metadata is truncated or exceeds its size limit.");
        }
    }
}
