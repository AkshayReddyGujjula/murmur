using System;
using System.IO;
using System.Text;

namespace Murmur.App.Update
{
    // Reads a managed resource (e.g. Murmur.VERSION) from an x64 .NET executable image by parsing
    // the PE headers and ECMA-335 metadata tables. Nothing is loaded or executed, and no file is
    // locked. Any structural problem throws InvalidDataException.
    public static class PeResources
    {
        // Murmur builds embed VERSION as this resource (scripts/build.mjs).
        public const string VersionResource = "Murmur.VERSION";

        public static string ReadVersion(byte[] image)
        {
            byte[] data = ReadManifestResource(image, VersionResource);
            if (data == null || data.Length > 256) return null;
            try
            {
                string text = new UTF8Encoding(false, true).GetString(data);
                return text.TrimStart('﻿').Trim();
            }
            catch (ArgumentException) { return null; }
        }

        // Null when the image has no resource with this exact name.
        public static byte[] ReadManifestResource(byte[] image, string name)
        {
            Image pe = new Image(image);
            if (pe.U16(0) != 0x5A4D) throw Bad();
            int nt = pe.I32(0x3C);
            if (pe.U32(nt) != 0x00004550) throw Bad();
            int coff = nt + 4;
            if (pe.U16(coff) != 0x8664) throw Bad(); // x64 only
            int sections = pe.U16(coff + 2);
            int optionalSize = pe.U16(coff + 16);
            int optional = coff + 20;
            if (pe.U16(optional) != 0x20B) throw Bad(); // PE32+
            if (pe.U32(optional + 108) < 15) throw Bad();
            int cliDirectory = optional + 112 + 14 * 8;
            pe.Sections = optional + optionalSize;
            pe.SectionCount = sections;
            if (sections <= 0 || sections > 96) throw Bad();

            int cli = pe.Offset(pe.U32(cliDirectory), 72);
            int metadata = pe.Offset(pe.U32(cli + 8), 16);
            uint resourcesRva = pe.U32(cli + 24);
            uint resourcesSize = pe.U32(cli + 28);

            if (pe.U32(metadata) != 0x424A5342) throw Bad();
            int versionLength = pe.I32(metadata + 12);
            if (versionLength < 0 || versionLength > 255) throw Bad();
            int cursor = metadata + 16 + versionLength + 2;
            int streams = pe.U16(cursor);
            cursor += 2;
            int tables = -1, strings = -1, stringsSize = 0;
            for (int s = 0; s < streams; s++)
            {
                int offset = pe.I32(cursor), size = pe.I32(cursor + 4);
                string streamName = pe.AsciiZ(cursor + 8, 32);
                cursor += 8 + ((streamName.Length + 4) & ~3);
                if (offset < 0 || size < 0) throw Bad();
                if (streamName == "#~") tables = metadata + offset;
                else if (streamName == "#Strings") { strings = metadata + offset; stringsSize = size; }
                else if (streamName == "#-") throw Bad(); // uncompressed (edit-and-continue) tables
                pe.Check(metadata + offset, size);
            }
            if (tables < 0 || strings < 0) throw Bad();
            return FindResource(pe, tables, strings, stringsSize, resourcesRva, resourcesSize, name);
        }

        // Column kinds: 2/4/8 fixed bytes; negative values are heaps, table indexes or coded indexes.
        private const int Str = -1, Guid = -2, Blob = -3;
        private const int TableBase = -100;   // TableBase - n = index into table n
        private const int CodedBase = -200;   // CodedBase - k = coded index kind k

        private static readonly int[][] Coded =
        {
            new[] { 0x02, 0x01, 0x1B },                                                     // 0 TypeDefOrRef
            new[] { 0x04, 0x08, 0x17 },                                                     // 1 HasConstant
            new[] { 0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E, 0x17, 0x14, 0x11, 0x1A, 0x1B, 0x20, 0x23,
                    0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B },                                   // 2 HasCustomAttribute
            new[] { 0x04, 0x08 },                                                           // 3 HasFieldMarshal
            new[] { 0x02, 0x06, 0x20 },                                                     // 4 HasDeclSecurity
            new[] { 0x02, 0x01, 0x1A, 0x06, 0x1B },                                         // 5 MemberRefParent
            new[] { 0x14, 0x17 },                                                           // 6 HasSemantics
            new[] { 0x06, 0x0A },                                                           // 7 MethodDefOrRef
            new[] { 0x04, 0x06 },                                                           // 8 MemberForwarded
            new[] { 0x26, 0x23, 0x27 },                                                     // 9 Implementation
            new[] { -1, -1, 0x06, 0x0A, -1 },                                               // 10 CustomAttributeType
            new[] { 0x00, 0x1A, 0x23, 0x01 },                                               // 11 ResolutionScope
        };
        private static readonly int[] CodedBits = { 2, 2, 5, 1, 2, 3, 1, 1, 1, 2, 3, 2 };

        private static int T(int table) { return TableBase - table; }
        private static int C(int kind) { return CodedBase - kind; }

        // ECMA-335 II.22 schemas for tables 0x00..0x28 (ManifestResource).
        private static readonly int[][] Schema =
        {
            new[] { 2, Str, Guid, Guid, Guid },                         // 00 Module
            new[] { C(11), Str, Str },                                  // 01 TypeRef
            new[] { 4, Str, Str, C(0), T(0x04), T(0x06) },              // 02 TypeDef
            new[] { T(0x04) },                                          // 03 FieldPtr
            new[] { 2, Str, Blob },                                     // 04 Field
            new[] { T(0x06) },                                          // 05 MethodPtr
            new[] { 4, 2, 2, Str, Blob, T(0x08) },                      // 06 MethodDef
            new[] { T(0x08) },                                          // 07 ParamPtr
            new[] { 2, 2, Str },                                        // 08 Param
            new[] { T(0x02), C(0) },                                    // 09 InterfaceImpl
            new[] { C(5), Str, Blob },                                  // 0A MemberRef
            new[] { 2, C(1), Blob },                                    // 0B Constant
            new[] { C(2), C(10), Blob },                                // 0C CustomAttribute
            new[] { C(3), Blob },                                       // 0D FieldMarshal
            new[] { 2, C(4), Blob },                                    // 0E DeclSecurity
            new[] { 2, 4, T(0x02) },                                    // 0F ClassLayout
            new[] { 4, T(0x04) },                                       // 10 FieldLayout
            new[] { Blob },                                             // 11 StandAloneSig
            new[] { T(0x02), T(0x14) },                                 // 12 EventMap
            new[] { T(0x14) },                                          // 13 EventPtr
            new[] { 2, Str, C(0) },                                     // 14 Event
            new[] { T(0x02), T(0x17) },                                 // 15 PropertyMap
            new[] { T(0x17) },                                          // 16 PropertyPtr
            new[] { 2, Str, Blob },                                     // 17 Property
            new[] { 2, T(0x06), C(6) },                                 // 18 MethodSemantics
            new[] { T(0x02), C(7), C(7) },                              // 19 MethodImpl
            new[] { Str },                                              // 1A ModuleRef
            new[] { Blob },                                             // 1B TypeSpec
            new[] { 2, C(8), Str, T(0x1A) },                            // 1C ImplMap
            new[] { 4, T(0x04) },                                       // 1D FieldRVA
            new[] { 4, 4 },                                             // 1E EncLog
            new[] { 4 },                                                // 1F EncMap
            new[] { 4, 8, 4, Blob, Str, Str },                          // 20 Assembly
            new[] { 4 },                                                // 21 AssemblyProcessor
            new[] { 4, 4, 4 },                                          // 22 AssemblyOS
            new[] { 8, 4, Blob, Str, Str, Blob },                       // 23 AssemblyRef
            new[] { 4, T(0x23) },                                       // 24 AssemblyRefProcessor
            new[] { 4, 4, 4, T(0x23) },                                 // 25 AssemblyRefOS
            new[] { 4, Str, Blob },                                     // 26 File
            new[] { 4, 4, Str, Str, C(9) },                             // 27 ExportedType
            new[] { 4, 4, Str, C(9) },                                  // 28 ManifestResource
        };

        private static byte[] FindResource(Image pe, int tables, int strings, int stringsSize,
            uint resourcesRva, uint resourcesSize, string name)
        {
            int heapSizes = pe.U8(tables + 6);
            ulong valid = pe.U64(tables + 8);
            if ((valid >> 0x2D) != 0) throw Bad(); // only tables defined by ECMA-335
            int[] rows = new int[64];
            int cursor = tables + 24;
            for (int t = 0; t < 64; t++)
            {
                if ((valid & (1UL << t)) == 0) continue;
                rows[t] = pe.I32(cursor);
                if (rows[t] < 0 || rows[t] > 0x00FFFFFF) throw Bad();
                cursor += 4;
            }
            const int manifestResource = 0x28;
            if (rows[manifestResource] == 0) return null;

            int stringIndex = (heapSizes & 1) != 0 ? 4 : 2;
            int guidIndex = (heapSizes & 2) != 0 ? 4 : 2;
            int blobIndex = (heapSizes & 4) != 0 ? 4 : 2;
            int[] widths = new int[manifestResource + 1];
            int[][] columns = new int[manifestResource + 1][];
            for (int t = 0; t <= manifestResource; t++)
            {
                columns[t] = new int[Schema[t].Length];
                int width = 0;
                for (int c = 0; c < Schema[t].Length; c++)
                {
                    int kind = Schema[t][c], size;
                    if (kind > 0) size = kind;
                    else if (kind == Str) size = stringIndex;
                    else if (kind == Guid) size = guidIndex;
                    else if (kind == Blob) size = blobIndex;
                    else if (kind <= CodedBase) size = CodedSize(CodedBase - kind, rows);
                    else size = rows[TableBase - kind] < 0x10000 ? 2 : 4;
                    columns[t][c] = size;
                    width += size;
                }
                widths[t] = width;
            }
            long start = cursor;
            for (int t = 0; t < manifestResource; t++) start += (long)widths[t] * rows[t];
            pe.Check(start, (long)widths[manifestResource] * rows[manifestResource]);
            int table = (int)start;

            int rowWidth = widths[manifestResource];
            int[] col = columns[manifestResource];
            for (int r = 0; r < rows[manifestResource]; r++)
            {
                int row = table + r * rowWidth;
                uint offset = pe.U32(row);
                int nameIndex = (int)pe.Sized(row + 8, col[2]);
                uint implementation = pe.Sized(row + 8 + col[2], col[3]);
                if (nameIndex < 0 || nameIndex >= stringsSize) throw Bad();
                string resourceName = pe.Utf8Z(strings + nameIndex, stringsSize - nameIndex);
                if (!String.Equals(resourceName, name, StringComparison.Ordinal)) continue;
                if (implementation != 0) throw Bad(); // must be embedded in this file
                if (resourcesSize < 4 || offset > resourcesSize - 4) throw Bad();
                ulong rva = (ulong)resourcesRva + offset;   // 64-bit: a 32-bit sum could wrap
                if (rva > UInt32.MaxValue) throw Bad();
                int at = pe.Offset((uint)rva, 4);
                int length = pe.I32(at);
                if (length < 0 || (long)offset + 4 + length > resourcesSize) throw Bad();
                pe.Offset((uint)rva, 4L + length);         // length prefix and data in the same section
                byte[] data = new byte[length];
                Buffer.BlockCopy(pe.Bytes, at + 4, data, 0, length);
                return data;
            }
            return null;
        }

        private static int CodedSize(int kind, int[] rows)
        {
            int max = 0;
            foreach (int t in Coded[kind]) if (t >= 0 && rows[t] > max) max = rows[t];
            return max < (1 << (16 - CodedBits[kind])) ? 2 : 4;
        }

        private static InvalidDataException Bad()
        {
            return new InvalidDataException("The update is not a valid Murmur executable.");
        }

        private sealed class Image
        {
            internal readonly byte[] Bytes;
            internal int Sections, SectionCount;

            internal Image(byte[] bytes)
            {
                if (bytes == null || bytes.Length < 512) throw Bad();
                Bytes = bytes;
            }

            internal void Check(long at, long length)
            {
                if (at < 0 || length < 0 || at + length > Bytes.Length) throw Bad();
            }

            internal int U8(int at) { Check(at, 1); return Bytes[at]; }
            internal int U16(int at) { Check(at, 2); return Bytes[at] | (Bytes[at + 1] << 8); }
            internal uint U32(int at) { Check(at, 4); return (uint)(Bytes[at] | (Bytes[at + 1] << 8) | (Bytes[at + 2] << 16) | (Bytes[at + 3] << 24)); }
            internal int I32(int at) { return (int)U32(at); }
            internal ulong U64(int at) { return U32(at) | ((ulong)U32(at + 4) << 32); }
            internal uint Sized(int at, int size) { return size == 2 ? (uint)U16(at) : U32(at); }

            // Maps an RVA to a file offset and checks that `length` bytes are inside the section.
            internal int Offset(uint rva, long length)
            {
                if (length < 0) throw Bad();
                for (int s = 0; s < SectionCount; s++)
                {
                    int header = Sections + s * 40;
                    uint virtualAddress = U32(header + 12);
                    uint rawSize = U32(header + 16);
                    uint rawPointer = U32(header + 20);
                    if (rva >= virtualAddress && (ulong)rva + (ulong)length <= (ulong)virtualAddress + rawSize)
                    {
                        long at = (long)rawPointer + (rva - virtualAddress);
                        Check(at, length);
                        return (int)at;
                    }
                }
                throw Bad();
            }

            internal string AsciiZ(int at, int max)
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < max; i++)
                {
                    int b = U8(at + i);
                    if (b == 0) return sb.ToString();
                    sb.Append((char)b);
                }
                throw Bad();
            }

            internal string Utf8Z(int at, int max)
            {
                for (int i = 0; i < max; i++)
                    if (U8(at + i) == 0) return Encoding.UTF8.GetString(Bytes, at, i);
                throw Bad();
            }
        }
    }
}
