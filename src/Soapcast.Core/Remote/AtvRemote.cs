using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Soapcast.Remote;

/// <summary>The Android TV Remote protocol v2 (what Google TV / Android TV phone remotes use): TLS with a self-signed
/// client certificate, varint-framed protobuf messages, pairing on port 6467 by a six-digit hex code shown on the TV,
/// then keys, volume and text on port 6466. Message layout follows Google's polo.proto and the remotemessage.proto
/// of the open-source androidtvremote2 client (Apache-2.0).</summary>
public sealed class AtvRemote(string name, string address, ISecretStore store, string clientName = "Soapcast", int pairPort = 6467, int remotePort = 6466)
    : IRemote, ICodePairing
{
    const int StatusOk = 200;
    // PING | KEY | IME | POWER | VOLUME | APP_LINK
    const int WantedFeatures = 1 | 2 | 4 | 32 | 64 | 512;

    SslStream? pairing;
    SslStream? remote;
    TcpClient? remoteTcp;
    CancellationTokenSource? loop;
    readonly SemaphoreSlim writeLock = new(1, 1);
    int imeCounter, fieldCounter;
    readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Name => name;
    string PairedKey => $"atv:{address}:paired";
    public bool IsPaired => store.Get(PairedKey) == "1";

    X509Certificate2 ClientCertificate()
    {
        if (store.Get("atv:cert") is { } pfx)
            return X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(pfx), null);
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={clientName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(clientName);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var bytes = cert.Export(X509ContentType.Pkcs12);
        store.Set("atv:cert", Convert.ToBase64String(bytes));
        return X509CertificateLoader.LoadPkcs12(bytes, null);
    }

    async Task<(TcpClient, SslStream)> Tls(int port, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            t.CancelAfter(TimeSpan.FromSeconds(6));
            await tcp.ConnectAsync(address, port, t.Token);
        }
        // The TV's certificate is self-signed: accepted for this connection only.
        var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = address,
            ClientCertificates = [ClientCertificate()],
        }, ct);
        return (tcp, ssl);
    }

    static ProtoWriter Outer() => new ProtoWriter().Int(1, 2).Int(2, StatusOk);

    async Task<Dictionary<int, List<object>>> PairingReply(int expectField, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        var msg = await ProtoReader.ReadFramedAsync(pairing!, t.Token) ?? throw new IOException("the TV closed the pairing connection");
        var f = ProtoReader.Fields(msg);
        if (f.Num(2) != StatusOk) throw new InvalidOperationException($"the TV refused the pairing (status {f.Num(2)})");
        if (!f.ContainsKey(expectField)) throw new InvalidOperationException($"unexpected pairing message");
        return f;
    }

    /// <summary>Starts pairing; the TV then shows a six-character hex code.</summary>
    public async Task StartPairingAsync(CancellationToken ct = default)
    {
        if (pairing is not null) await pairing.DisposeAsync();
        (_, pairing) = await Tls(pairPort, ct);
        await pairing.WriteAsync(Outer().Msg(10, new ProtoWriter().Str(1, "atvremote").Str(2, clientName)).Framed(), ct);
        await PairingReply(11, ct);
        var encoding = new ProtoWriter().Int(1, 3).Int(2, 6); // hexadecimal, 6 symbols
        await pairing.WriteAsync(Outer().Msg(20, new ProtoWriter().Msg(1, encoding).Int(3, 1)).Framed(), ct);
        await PairingReply(20, ct);
        await pairing.WriteAsync(Outer().Msg(30, new ProtoWriter().Msg(1, encoding).Int(2, 1)).Framed(), ct);
        await PairingReply(31, ct);
    }

    public async Task FinishPairingAsync(string code, CancellationToken ct = default)
    {
        if (pairing is null) throw new InvalidOperationException("start pairing first");
        code = code.Trim().ToUpperInvariant();
        if (code.Length != 6 || !code.All(Uri.IsHexDigit)) throw new ArgumentException("the code is six characters, 0-9 and A-F");
        var serverCert = new X509Certificate2(pairing.RemoteCertificate ?? throw new IOException("no TV certificate"));
        using var client = ClientCertificate();
        var secret = PairingSecret(client.GetRSAPublicKey()!.ExportParameters(false), serverCert.GetRSAPublicKey()!.ExportParameters(false), code)
            ?? throw new ArgumentException("that code doesn't match the TV");
        await pairing.WriteAsync(Outer().Msg(40, new ProtoWriter().Bytes(1, secret)).Framed(), ct);
        await PairingReply(41, ct);
        store.Set(PairedKey, "1");
        await pairing.DisposeAsync();
        pairing = null;
    }

    /// <summary>SHA-256 over the client modulus and exponent, the server modulus and exponent (minimal big-endian
    /// bytes) and the last four code digits as two bytes; the first two digits must equal the hash's first byte.
    /// Null when they don't, which means a mistyped code.</summary>
    public static byte[]? PairingSecret(RSAParameters client, RSAParameters server, string code)
    {
        static byte[] Trim(byte[] b) { int i = 0; while (i < b.Length - 1 && b[i] == 0) i++; return b[i..]; }
        var input = Trim(client.Modulus!).Concat(Trim(client.Exponent!)).Concat(Trim(server.Modulus!)).Concat(Trim(server.Exponent!))
            .Concat(Convert.FromHexString(code[2..])).ToArray();
        var hash = SHA256.HashData(input);
        return hash[0] == Convert.ToByte(code[..2], 16) ? hash : null;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (!IsPaired) throw new InvalidOperationException("pair with the TV first");
        try { (remoteTcp, remote) = await Tls(remotePort, ct); }
        catch (Exception e) when (e is AuthenticationException or IOException)
        {
            // The TV drops certificates it doesn't know (paired with another phone, or reset).
            store.Set(PairedKey, null);
            throw new InvalidOperationException("the TV no longer knows this phone: pair again", e);
        }
        loop = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoop(remote, loop.Token));
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        await started.Task.WaitAsync(t.Token);
    }

    async Task Send(ProtoWriter msg, CancellationToken ct)
    {
        var s = remote ?? throw new InvalidOperationException($"not connected to {name}");
        await writeLock.WaitAsync(ct);
        try { await s.WriteAsync(msg.Framed(), ct); }
        finally { writeLock.Release(); }
    }

    async Task ReadLoop(SslStream s, CancellationToken ct)
    {
        int features = WantedFeatures;
        try
        {
            while (!ct.IsCancellationRequested && await ProtoReader.ReadFramedAsync(s, ct) is { } msg)
            {
                var f = ProtoReader.Fields(msg);
                if (f.Sub(1) is { } cfg)
                {
                    features = WantedFeatures & (int)ProtoReader.Fields(cfg).Num(1);
                    var info = new ProtoWriter().Int(3, 1).Str(4, "1").Str(5, "atvremote").Str(6, "1.0.0");
                    await Send(new ProtoWriter().Msg(1, new ProtoWriter().Int(1, features).Msg(2, info)), ct);
                }
                else if (f.ContainsKey(2)) await Send(new ProtoWriter().Msg(2, new ProtoWriter().Int(1, features)), ct);
                else if (f.Sub(8) is { } ping) await Send(new ProtoWriter().Msg(9, new ProtoWriter().Int(1, (long)ProtoReader.Fields(ping).Num(1))), ct);
                else if (f.ContainsKey(40)) started.TrySetResult();
                else if (f.Sub(20) is { } ime)
                {
                    var im = ProtoReader.Fields(ime);
                    if (im.Sub(1) is { } app && (int)ProtoReader.Fields(app).Num(1) is > 0 and var c) imeCounter = c;
                    if (im.Sub(2) is { } tf) fieldCounter = (int)ProtoReader.Fields(tf).Num(1);
                }
                else if (f.Sub(22) is { } show && ProtoReader.Fields(show).Sub(2) is { } tfs)
                    fieldCounter = (int)ProtoReader.Fields(tfs).Num(1);
                else if (f.Sub(21) is { } edit && (int)ProtoReader.Fields(edit).Num(1) is > 0 and var ic)
                    imeCounter = ic;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.W($"{name}: remote connection lost: {e.Message}"); }
        started.TrySetException(new IOException("the TV closed the remote connection"));
    }

    // Direction 3 = SHORT: one press.
    Task Press(int keyCode, CancellationToken ct) => Send(new ProtoWriter().Msg(10, new ProtoWriter().Int(1, keyCode).Int(2, 3)), ct);

    public Task KeyAsync(RemoteKey key, CancellationToken ct = default) => Press(AndroidKeys.Code(key), ct);

    /// <summary>Inserts the text into the focused field (IME batch edit) once the TV has reported a text field;
    /// otherwise falls back to key presses for letters, digits and space.</summary>
    public async Task TextAsync(string text, CancellationToken ct = default)
    {
        if (imeCounter > 0 || fieldCounter > 0)
        {
            var obj = new ProtoWriter().Int(1, text.Length).Int(2, text.Length).Str(3, text);
            var edit = new ProtoWriter().Int(1, imeCounter).Int(2, fieldCounter).Msg(3, new ProtoWriter().Int(1, 1).Msg(2, obj));
            await Send(new ProtoWriter().Msg(21, edit), ct);
            return;
        }
        await TypeByKeys.SendAsync(text, async c =>
        {
            var code = char.ToUpperInvariant(c) switch
            {
                >= 'A' and <= 'Z' and var u => 29 + (u - 'A'),
                >= '0' and <= '9' and var d => 7 + (d - '0'),
                ' ' => 62,
                _ => -1,
            };
            if (code < 0) return false;
            await Press(code, ct);
            return true;
        });
    }

    public async ValueTask DisposeAsync()
    {
        loop?.Cancel();
        if (pairing is not null) await pairing.DisposeAsync();
        if (remote is not null) await remote.DisposeAsync();
        remoteTcp?.Dispose();
        pairing = remote = null;
    }
}
