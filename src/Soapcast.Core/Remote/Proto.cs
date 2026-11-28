using System.Text;

namespace Soapcast.Remote;

/// <summary>Just enough protobuf (varints and length-delimited fields) for the Android TV remote messages.</summary>
internal sealed class ProtoWriter
{
    readonly MemoryStream ms = new();

    public static void Varint(Stream s, ulong v)
    {
        while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; }
        s.WriteByte((byte)v);
    }

    public ProtoWriter Int(int field, long value)
    {
        Varint(ms, (ulong)(field << 3));
        Varint(ms, (ulong)value);
        return this;
    }

    public ProtoWriter Bytes(int field, ReadOnlySpan<byte> value)
    {
        Varint(ms, (ulong)((field << 3) | 2));
        Varint(ms, (ulong)value.Length);
        ms.Write(value);
        return this;
    }

    public ProtoWriter Str(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));
    public ProtoWriter Msg(int field, ProtoWriter inner) => Bytes(field, inner.ToArray());
    public byte[] ToArray() => ms.ToArray();

    /// <summary>The message with its varint length in front, as both remote ports frame them.</summary>
    public byte[] Framed()
    {
        var body = ToArray();
        var f = new MemoryStream();
        Varint(f, (ulong)body.Length);
        f.Write(body);
        return f.ToArray();
    }
}

/// <summary>Reads the top-level fields of a protobuf message: varints as numbers, length-delimited fields as bytes.</summary>
internal static class ProtoReader
{
    public static ulong ReadVarint(ReadOnlySpan<byte> b, ref int i)
    {
        ulong v = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            var x = b[i++];
            v |= (ulong)(x & 0x7f) << shift;
            if (x < 0x80) return v;
        }
        throw new FormatException("bad varint");
    }

    public static Dictionary<int, List<object>> Fields(ReadOnlySpan<byte> b)
    {
        var d = new Dictionary<int, List<object>>();
        int i = 0;
        while (i < b.Length)
        {
            var key = ReadVarint(b, ref i);
            int field = (int)(key >> 3), wire = (int)(key & 7);
            object val = wire switch
            {
                0 => ReadVarint(b, ref i),
                2 => ReadBytes(b, ref i),
                1 => Skip(ref i, 8),
                5 => Skip(ref i, 4),
                _ => throw new FormatException($"wire type {wire}"),
            };
            if (!d.TryGetValue(field, out var list)) d[field] = list = [];
            list.Add(val);
        }
        return d;
    }

    static byte[] ReadBytes(ReadOnlySpan<byte> b, ref int i)
    {
        var n = (int)ReadVarint(b, ref i);
        var r = b.Slice(i, n).ToArray();
        i += n;
        return r;
    }

    static ulong Skip(ref int i, int n) { i += n; return 0; }

    public static ulong Num(this Dictionary<int, List<object>> f, int field) =>
        f.TryGetValue(field, out var l) && l[0] is ulong v ? v : 0;

    public static byte[]? Sub(this Dictionary<int, List<object>> f, int field) =>
        f.TryGetValue(field, out var l) && l[0] is byte[] b ? b : null;

    public static async Task<byte[]?> ReadFramedAsync(Stream s, CancellationToken ct)
    {
        ulong len = 0;
        var one = new byte[1];
        for (int shift = 0; ; shift += 7)
        {
            if (await s.ReadAsync(one, ct) == 0) return null;
            len |= (ulong)(one[0] & 0x7f) << shift;
            if (one[0] < 0x80) break;
            if (shift > 28) throw new FormatException("bad length");
        }
        if (len > 1 << 20) throw new FormatException("message too large");
        var buf = new byte[len];
        await s.ReadExactlyAsync(buf, ct);
        return buf;
    }
}
