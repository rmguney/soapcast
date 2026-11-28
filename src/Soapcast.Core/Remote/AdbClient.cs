using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Soapcast.Remote;

/// <summary>A minimal client for the ADB wire protocol over TCP (a device with network debugging on port 5555; the
/// TLS-paired "wireless debugging" of newer phones is a different protocol and not supported). Message format and
/// authentication follow AOSP's adb and the open-source AdbLib client.</summary>
public sealed class AdbClient : IAsyncDisposable
{
    public const uint Cnxn = 0x4e584e43, Auth = 0x48545541, Open = 0x4e45504f, Okay = 0x59414b4f, Clse = 0x45534c43, Wrte = 0x45545257;
    const uint Version = 0x01000000, AuthToken = 1, AuthSignature = 2, AuthRsaPublic = 3;
    const int OurMaxData = 256 * 1024;

    readonly TcpClient tcp;
    readonly NetworkStream ns;
    readonly SemaphoreSlim writeLock = new(1, 1);
    readonly ConcurrentDictionary<uint, AdbStream> streams = new();
    readonly CancellationTokenSource cts = new();
    uint nextLocalId;
    Task? reader;

    public int MaxData { get; private set; } = 4096;
    public string Banner { get; private set; } = "";

    AdbClient(TcpClient tcp) { this.tcp = tcp; ns = tcp.GetStream(); }

    /// <summary>Connects and authenticates. A key the device doesn't know yet makes it show an "allow debugging?"
    /// prompt; this waits up to <paramref name="promptWait"/> for the user to accept it.</summary>
    public static async Task<AdbClient> ConnectAsync(string host, int port, RSA key, TimeSpan promptWait, CancellationToken ct = default)
    {
        var tcp = new TcpClient { NoDelay = true };
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            t.CancelAfter(TimeSpan.FromSeconds(6));
            await tcp.ConnectAsync(host, port, t.Token);
        }
        var c = new AdbClient(tcp);
        try { await c.Handshake(key, promptWait, ct); }
        catch { await c.DisposeAsync(); throw; }
        c.reader = Task.Run(c.ReadLoop);
        return c;
    }

    async Task Handshake(RSA key, TimeSpan promptWait, CancellationToken ct)
    {
        await Send(Cnxn, Version, OurMaxData, Encoding.UTF8.GetBytes("host::\0"), ct);
        bool sentSignature = false;
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var m = await Receive(t.Token);
            if (m.Command == Cnxn)
            {
                MaxData = (int)Math.Min(m.Arg1, OurMaxData);
                Banner = Encoding.UTF8.GetString(m.Data).TrimEnd('\0');
                return;
            }
            if (m.Command != Auth || m.Arg0 != AuthToken) throw new IOException($"unexpected ADB message {m.Command:x8}");
            if (!sentSignature)
            {
                await Send(Auth, AuthSignature, 0, SignToken(key, m.Data), ct);
                sentSignature = true;
            }
            else
            {
                // Unknown key: send it so the device can ask its user, and give them time to answer.
                await Send(Auth, AuthRsaPublic, 0, PublicKeyPayload(key, "soapcast@phone"), ct);
                t.CancelAfter(promptWait);
            }
        }
    }

    /// <summary>The 20-byte token is signed as if it were a SHA-1 digest (PKCS#1 v1.5 with the SHA-1 DigestInfo).</summary>
    public static byte[] SignToken(RSA key, byte[] token) => key.SignHash(token, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);

    /// <summary>The public key in adb's own format (android_pubkey: little-endian words of n, n0inv and R^2 mod n),
    /// base64-encoded, then " user@host" and a NUL, as adb sends it and stores it in adbkey.pub.</summary>
    public static byte[] PublicKeyPayload(RSA key, string userAtHost) =>
        Encoding.UTF8.GetBytes(Convert.ToBase64String(EncodePublicKey(key.ExportParameters(false))) + " " + userAtHost + "\0");

    public static byte[] EncodePublicKey(RSAParameters p)
    {
        int bytes = p.Modulus!.Length, words = bytes / 4;
        var n = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
        var r32 = BigInteger.One << 32;
        var n0inv = (uint)((r32 - ModInverse(n % r32, r32)) % r32);
        var rr = BigInteger.ModPow(BigInteger.One << (bytes * 8), 2, n);
        var buf = new byte[4 + 4 + bytes + bytes + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)words);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), n0inv);
        WriteLittle(n, buf.AsSpan(8, bytes));
        WriteLittle(rr, buf.AsSpan(8 + bytes, bytes));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8 + 2 * bytes), (uint)new BigInteger(p.Exponent!, isUnsigned: true, isBigEndian: true));
        return buf;
    }

    static void WriteLittle(BigInteger v, Span<byte> dst)
    {
        var b = v.ToByteArray(isUnsigned: true, isBigEndian: false);
        b.AsSpan(0, Math.Min(b.Length, dst.Length)).CopyTo(dst);
    }

    static BigInteger ModInverse(BigInteger a, BigInteger m)
    {
        BigInteger g = m, x = 0, x1 = 1, a1 = a;
        while (a1 != 0)
        {
            var q = g / a1;
            (g, a1) = (a1, g - q * a1);
            (x, x1) = (x1, x - q * x1);
        }
        return ((x % m) + m) % m;
    }

    internal readonly record struct Message(uint Command, uint Arg0, uint Arg1, byte[] Data);

    internal static byte[] Encode(uint cmd, uint arg0, uint arg1, ReadOnlySpan<byte> data)
    {
        var buf = new byte[24 + data.Length];
        var s = buf.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], arg0);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], arg1);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], (uint)data.Length);
        uint sum = 0;
        foreach (var b in data) sum += b;
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], sum);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..], cmd ^ 0xffffffff);
        data.CopyTo(s[24..]);
        return buf;
    }

    async Task Send(uint cmd, uint arg0, uint arg1, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var msg = Encode(cmd, arg0, arg1, data.Span);
        await writeLock.WaitAsync(ct);
        try { await ns.WriteAsync(msg, ct); }
        finally { writeLock.Release(); }
    }

    async Task<Message> Receive(CancellationToken ct)
    {
        var head = new byte[24];
        await ns.ReadExactlyAsync(head, ct);
        uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(head), len = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
        if ((cmd ^ 0xffffffff) != BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(20)) || len > 16 * 1024 * 1024)
            throw new IOException("bad ADB message header");
        var data = new byte[len];
        if (len > 0) await ns.ReadExactlyAsync(data, ct);
        return new Message(cmd, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4)), BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8)), data);
    }

    async Task ReadLoop()
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var m = await Receive(cts.Token);
                if (!streams.TryGetValue(m.Arg1, out var s)) continue;
                switch (m.Command)
                {
                    case Okay: s.OnOkay(m.Arg0); break;
                    case Wrte:
                        s.OnData(m.Data);
                        await Send(Okay, s.LocalId, s.RemoteId, ReadOnlyMemory<byte>.Empty, cts.Token);
                        break;
                    case Clse:
                        streams.TryRemove(m.Arg1, out _);
                        s.OnClosed();
                        break;
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        foreach (var s in streams.Values) s.OnClosed();
        streams.Clear();
    }

    /// <summary>Opens a service stream such as <c>shell:</c> or <c>exec:cmd</c>.</summary>
    public async Task<AdbStream> OpenAsync(string destination, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextLocalId);
        var s = new AdbStream(this, id);
        streams[id] = s;
        await Send(Open, id, 0, Encoding.UTF8.GetBytes(destination + "\0"), ct);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        await s.Opened.WaitAsync(t.Token);
        return s;
    }

    public async Task<string> ExecAsync(string command, CancellationToken ct = default)
    {
        await using var s = await OpenAsync("exec:" + command, ct);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal Task WriteAsync(AdbStream s, ReadOnlyMemory<byte> data, CancellationToken ct) => Send(Wrte, s.LocalId, s.RemoteId, data, ct);
    internal Task CloseAsync(AdbStream s)
    {
        streams.TryRemove(s.LocalId, out _);
        return Send(Clse, s.LocalId, s.RemoteId, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        tcp.Dispose();
        if (reader is not null) { try { await reader; } catch { } }
    }
}

/// <summary>One ADB service stream as a .NET stream. Writes wait for the device's OKAY before the next one, as the
/// protocol's flow control requires.</summary>
public sealed class AdbStream : Stream
{
    readonly AdbClient client;
    readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
    readonly TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SemaphoreSlim canWrite = new(0, 1);
    ReadOnlyMemory<byte> current;
    bool closed;

    internal AdbStream(AdbClient client, uint localId) { this.client = client; LocalId = localId; }

    internal uint LocalId { get; }
    internal uint RemoteId { get; private set; }
    internal Task Opened => opened.Task;

    internal void OnOkay(uint remoteId)
    {
        RemoteId = remoteId;
        if (!opened.Task.IsCompleted) opened.TrySetResult();
        else if (canWrite.CurrentCount == 0) canWrite.Release();
    }

    internal void OnData(byte[] data) => incoming.Writer.TryWrite(data);

    internal void OnClosed()
    {
        closed = true;
        opened.TrySetException(new IOException("the device refused the stream"));
        incoming.Writer.TryComplete();
        if (canWrite.CurrentCount == 0) canWrite.Release();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (current.IsEmpty)
        {
            if (!await incoming.Reader.WaitToReadAsync(ct)) return 0;
            incoming.Reader.TryRead(out var next);
            current = next ?? ReadOnlyMemory<byte>.Empty;
        }
        int n = Math.Min(buffer.Length, current.Length);
        current[..n].CopyTo(buffer);
        current = current[n..];
        return n;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        for (int off = 0; off < buffer.Length;)
        {
            if (closed) throw new IOException("stream closed");
            int n = Math.Min(client.MaxData, buffer.Length - off);
            await client.WriteAsync(this, buffer.Slice(off, n), ct);
            await canWrite.WaitAsync(ct);
            off += n;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (!closed) { closed = true; try { await client.CloseAsync(this); } catch { } }
        incoming.Writer.TryComplete();
        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !closed) { closed = true; _ = client.CloseAsync(this); }
        incoming.Writer.TryComplete();
        base.Dispose(disposing);
    }
}
