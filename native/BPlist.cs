using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Sound2Max
{
    /// <summary>Minimal Apple Binary Plist (bplist00) encoder and decoder for AirPlay 2.</summary>
    internal static class BPlist
    {
        public static byte[] Encode(object root)
        {
            var objects = new List<object>();
            Collect(root, objects);

            int count = objects.Count;
            int refSize = count <= 0xFF ? 1 : (count <= 0xFFFF ? 2 : 4);

            var ms = new MemoryStream();
            byte[] header = Encoding.ASCII.GetBytes("bplist00");
            ms.Write(header, 0, header.Length);

            var offsets = new long[count];
            // Map object index in traversal order by re-assigning refs deterministically
            var indexQueue = new Queue<int>();
            var assigned = new List<object>();
            var childRefs = new Dictionary<int, List<int>>();
            Flatten(root, assigned, childRefs);

            count = assigned.Count;
            refSize = count <= 0xFF ? 1 : (count <= 0xFFFF ? 2 : 4);
            offsets = new long[count];

            for (int i = 0; i < count; i++)
            {
                offsets[i] = ms.Position;
                object obj = assigned[i];
                if (obj is bool)
                {
                    ms.WriteByte((bool)obj ? (byte)0x09 : (byte)0x08);
                }
                else if (obj is int || obj is long || obj is uint || obj is ulong)
                {
                    WriteIntObject(ms, Convert.ToInt64(obj));
                }
                else if (obj is byte[])
                {
                    byte[] data = (byte[])obj;
                    WriteMarkerAndLen(ms, 0x40, data.Length);
                    ms.Write(data, 0, data.Length);
                }
                else if (obj is string)
                {
                    string str = (string)obj;
                    if (IsAscii(str))
                    {
                        byte[] ascii = Encoding.ASCII.GetBytes(str);
                        WriteMarkerAndLen(ms, 0x50, ascii.Length);
                        ms.Write(ascii, 0, ascii.Length);
                    }
                    else
                    {
                        byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(str);
                        WriteMarkerAndLen(ms, 0x60, str.Length);
                        ms.Write(utf16, 0, utf16.Length);
                    }
                }
                else if (obj is IList<object>)
                {
                    var refs = childRefs[i];
                    WriteMarkerAndLen(ms, 0xA0, refs.Count);
                    for (int r = 0; r < refs.Count; r++) WriteSizedUInt(ms, (ulong)refs[r], refSize);
                }
                else if (obj is IDictionary<string, object>)
                {
                    var refs = childRefs[i];
                    int pairs = refs.Count / 2;
                    WriteMarkerAndLen(ms, 0xD0, pairs);
                    for (int r = 0; r < refs.Count; r++) WriteSizedUInt(ms, (ulong)refs[r], refSize);
                }
                else
                {
                    throw new NotSupportedException("Unsupported bplist type: " + (obj == null ? "null" : obj.GetType().Name));
                }
            }

            long offsetTablePos = ms.Position;
            int offsetSize = offsetTablePos <= 0xFF ? 1 : (offsetTablePos <= 0xFFFF ? 2 : 4);
            for (int i = 0; i < count; i++)
                WriteSizedUInt(ms, (ulong)offsets[i], offsetSize);

            byte[] trailer = new byte[32];
            trailer[6] = (byte)offsetSize;
            trailer[7] = (byte)refSize;
            ByteUtil.WriteBE64(trailer, 8, (ulong)count);
            ByteUtil.WriteBE64(trailer, 16, 0UL);
            ByteUtil.WriteBE64(trailer, 24, (ulong)offsetTablePos);
            ms.Write(trailer, 0, 32);
            return ms.ToArray();
        }

        private static void Collect(object obj, List<object> list)
        {
            list.Add(obj);
            var arr = obj as IList<object>;
            if (arr != null)
            {
                for (int i = 0; i < arr.Count; i++) Collect(arr[i], list);
                return;
            }
            var dict = obj as IDictionary<string, object>;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    Collect(kv.Key, list);
                    Collect(kv.Value, list);
                }
            }
        }

        private static int Flatten(object obj, List<object> assigned, Dictionary<int, List<int>> childRefs)
        {
            int idx = assigned.Count;
            assigned.Add(obj);
            var arr = obj as IList<object>;
            if (arr != null)
            {
                var refs = new List<int>(arr.Count);
                for (int i = 0; i < arr.Count; i++) refs.Add(Flatten(arr[i], assigned, childRefs));
                childRefs[idx] = refs;
                return idx;
            }
            var dict = obj as IDictionary<string, object>;
            if (dict != null)
            {
                var keyRefs = new List<int>(dict.Count);
                var valRefs = new List<int>(dict.Count);
                foreach (var kv in dict)
                {
                    keyRefs.Add(Flatten(kv.Key, assigned, childRefs));
                    valRefs.Add(Flatten(kv.Value, assigned, childRefs));
                }
                var all = new List<int>(keyRefs.Count + valRefs.Count);
                all.AddRange(keyRefs);
                all.AddRange(valRefs);
                childRefs[idx] = all;
            }
            return idx;
        }

        private static bool IsAscii(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (s[i] > 127) return false;
            return true;
        }

        private static void WriteMarkerAndLen(MemoryStream ms, byte baseType, int length)
        {
            if (length < 15)
            {
                ms.WriteByte((byte)(baseType | length));
            }
            else
            {
                ms.WriteByte((byte)(baseType | 0x0F));
                WriteIntObject(ms, length);
            }
        }

        private static void WriteIntObject(MemoryStream ms, long val)
        {
            if (val < 0)
            {
                ms.WriteByte(0x13);
                WriteSizedUInt(ms, unchecked((ulong)val), 8);
            }
            else if (val <= 0xFF)
            {
                ms.WriteByte(0x10);
                ms.WriteByte((byte)val);
            }
            else if (val <= 0xFFFF)
            {
                ms.WriteByte(0x11);
                WriteSizedUInt(ms, (ulong)val, 2);
            }
            else if (val <= 0xFFFFFFFFL)
            {
                ms.WriteByte(0x12);
                WriteSizedUInt(ms, (ulong)val, 4);
            }
            else
            {
                ms.WriteByte(0x13);
                WriteSizedUInt(ms, (ulong)val, 8);
            }
        }

        private static void WriteSizedUInt(MemoryStream ms, ulong v, int size)
        {
            for (int shift = (size - 1) * 8; shift >= 0; shift -= 8)
                ms.WriteByte((byte)((v >> shift) & 0xFF));
        }

        public static object Decode(byte[] data)
        {
            if (data == null || data.Length < 40)
                throw new InvalidDataException("Invalid bplist length");
            string magic = Encoding.ASCII.GetString(data, 0, 8);
            if (!magic.StartsWith("bplist00"))
                throw new InvalidDataException("Invalid bplist header");

            int tr = data.Length - 32;
            int offsetSize = data[tr + 6];
            int refSize = data[tr + 7];
            int numObjects = (int)ByteUtil.ReadBE64(data, tr + 8);
            int topObject = (int)ByteUtil.ReadBE64(data, tr + 16);
            int offsetTableOff = (int)ByteUtil.ReadBE64(data, tr + 24);

            var offsets = new int[numObjects];
            for (int i = 0; i < numObjects; i++)
                offsets[i] = (int)ReadSizedUInt(data, offsetTableOff + i * offsetSize, offsetSize);

            return ReadObject(data, offsets, refSize, topObject);
        }

        private static ulong ReadSizedUInt(byte[] data, int off, int size)
        {
            ulong v = 0;
            for (int i = 0; i < size; i++) v = (v << 8) | data[off + i];
            return v;
        }

        private static int ReadCount(byte[] data, int off, byte marker, out int nextOff)
        {
            int low = marker & 0x0F;
            if (low != 0x0F)
            {
                nextOff = off + 1;
                return low;
            }
            byte intMarker = data[off + 1];
            int intBytes = 1 << (intMarker & 0x0F);
            int val = (int)ReadSizedUInt(data, off + 2, intBytes);
            nextOff = off + 2 + intBytes;
            return val;
        }

        private static object ReadObject(byte[] data, int[] offsets, int refSize, int idx)
        {
            int off = offsets[idx];
            byte marker = data[off];
            int type = marker & 0xF0;

            if (marker == 0x00) return null;
            if (marker == 0x08) return false;
            if (marker == 0x09) return true;

            if (type == 0x10)
            {
                int nbytes = 1 << (marker & 0x0F);
                ulong raw = ReadSizedUInt(data, off + 1, nbytes);
                if (nbytes == 8) return unchecked((long)raw);
                return (long)raw;
            }
            if (type == 0x20)
            {
                int nbytes = 1 << (marker & 0x0F);
                byte[] rev = new byte[nbytes];
                for (int i = 0; i < nbytes; i++) rev[i] = data[off + 1 + (nbytes - 1 - i)];
                return nbytes == 4 ? (double)BitConverter.ToSingle(rev, 0) : BitConverter.ToDouble(rev, 0);
            }
            if (type == 0x40)
            {
                int start;
                int len = ReadCount(data, off, marker, out start);
                byte[] bytes = new byte[len];
                Buffer.BlockCopy(data, start, bytes, 0, len);
                return bytes;
            }
            if (type == 0x50)
            {
                int start;
                int len = ReadCount(data, off, marker, out start);
                return Encoding.ASCII.GetString(data, start, len);
            }
            if (type == 0x60)
            {
                int start;
                int chars = ReadCount(data, off, marker, out start);
                return Encoding.BigEndianUnicode.GetString(data, start, chars * 2);
            }
            if (type == 0xA0)
            {
                int start;
                int count = ReadCount(data, off, marker, out start);
                var list = new List<object>(count);
                for (int i = 0; i < count; i++)
                {
                    int r = (int)ReadSizedUInt(data, start + i * refSize, refSize);
                    list.Add(ReadObject(data, offsets, refSize, r));
                }
                return list;
            }
            if (type == 0xD0)
            {
                int start;
                int count = ReadCount(data, off, marker, out start);
                var dict = new Dictionary<string, object>(count);
                for (int i = 0; i < count; i++)
                {
                    int kr = (int)ReadSizedUInt(data, start + i * refSize, refSize);
                    int vr = (int)ReadSizedUInt(data, start + (count + i) * refSize, refSize);
                    string k = Convert.ToString(ReadObject(data, offsets, refSize, kr));
                    object v = ReadObject(data, offsets, refSize, vr);
                    dict[k] = v;
                }
                return dict;
            }
            return null;
        }
    }
}
