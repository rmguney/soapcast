namespace Soapcast.Remote;

/// <summary>Splits an Annex B byte stream into NAL units, each with its start code. A unit is complete when the next
/// start code arrives; on a live screen that only changes now and then, <see cref="Flush"/> hands over the last one
/// once the stream has gone quiet.</summary>
public sealed class AnnexB
{
    readonly List<byte> pending = new(1 << 16);

    public IEnumerable<byte[]> Push(ReadOnlySpan<byte> data)
    {
        pending.AddRange(data);
        var done = new List<byte[]>();
        int start = FindStart(0);
        if (start < 0) return done;
        while (true)
        {
            int next = FindStart(start + 3);
            if (next < 0) break;
            done.Add(pending.GetRange(start, next - start).ToArray());
            start = next;
        }
        pending.RemoveRange(0, start);
        return done;
    }

    /// <summary>The buffered unit, if any; call when no more data has come for a while.</summary>
    public byte[]? Flush()
    {
        if (pending.Count <= 4 || FindStart(0) != 0) return null;
        var nal = pending.ToArray();
        pending.Clear();
        return nal;
    }

    int FindStart(int from)
    {
        for (int i = from; i + 2 < pending.Count; i++)
            if (pending[i] == 0 && pending[i + 1] == 0 && pending[i + 2] == 1) return i > from && pending[i - 1] == 0 ? i - 1 : i;
        return -1;
    }
}
