using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SmartCloud.Protocol;

internal sealed class ProbeFtp
{
    private const int DefaultPort = 21;
    private readonly string _host;
    private readonly int _port;
    private readonly string _user;
    private readonly string _password;

    public ProbeFtp(Uri ftpUri, Uri controlEndpoint)
    {
        ArgumentNullException.ThrowIfNull(ftpUri);
        ArgumentNullException.ThrowIfNull(controlEndpoint);
        if (!ftpUri.IsAbsoluteUri || ftpUri.Scheme != Uri.UriSchemeFtp ||
            ftpUri.AbsolutePath != "/" || ftpUri.Query.Length != 0 || ftpUri.Fragment.Length != 0 ||
            ftpUri.DnsSafeHost.Length == 0 || !controlEndpoint.IsAbsoluteUri ||
            !string.Equals(ftpUri.DnsSafeHost, controlEndpoint.DnsSafeHost, StringComparison.OrdinalIgnoreCase) ||
            ftpUri.Port is < 1 or > 65535 || (ftpUri.Port != DefaultPort && !ftpUri.IsLoopback))
        {
            throw new ArgumentException("FTP must point to the root of the control endpoint's host on an allowed port.", nameof(ftpUri));
        }

        string userInfo = ftpUri.UserInfo;
        int separator = userInfo.IndexOf(':');
        if (separator <= 0)
            throw new ArgumentException("FTP credentials are required.", nameof(ftpUri));

        _user = Uri.UnescapeDataString(userInfo[..separator]);
        _password = Uri.UnescapeDataString(userInfo[(separator + 1)..]);
        if (_user.AsSpan().ContainsAny('\r', '\n') || _password.AsSpan().ContainsAny('\r', '\n'))
            throw new ArgumentException("FTP credentials may not contain line breaks.", nameof(ftpUri));

        _host = ftpUri.DnsSafeHost;
        _port = ftpUri.Port;
    }

    public async Task<long?> SizeAsync(string path, CancellationToken cancellationToken)
    {
        ValidatePath(path);
        using var control = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var reply = await control.CommandAsync("SIZE", path, cancellationToken).ConfigureAwait(false);
        if (reply.Code == 550)
            return null;

        reply.Require(213);
        if (!long.TryParse(reply.Payload.Span, NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            throw new ProbeFtpException(reply.Code);
        return size;
    }

    // STOR is only attempted after the same control session fails to find the content key.
    public async Task<int> PutAsync(string path, Stream source, long length, CancellationToken cancellationToken,
        IProgress<(long Received, long? Total)>? progress)
    {
        ValidatePath(path);
        for (int attempt = 0; ; attempt++)
        {
            bool storeStarted = false;
            long uploaded = 0;
            try
            {
                using var control = await OpenAsync(cancellationToken).ConfigureAwait(false);
                var prior = await control.CommandAsync("SIZE", path, cancellationToken).ConfigureAwait(false);
                if (prior.Code != 550)
                    throw new ProbeFtpException(prior.Code);
                int port = await GetPassivePortAsync(control, cancellationToken).ConfigureAwait(false);
                using (var upload = new TcpClient())
                {
                    // Never use the server-supplied PASV address or resolve the host again.
                    try
                    {
                        await upload.ConnectAsync(control.PeerAddress, port, cancellationToken).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                        throw new ProbeFtpException(0);
                    }

                    storeStarted = true;
                    var ready = await control.CommandAsync("STOR", path, cancellationToken).ConfigureAwait(false);
                    if (ready.Code is not (125 or 150))
                        throw new ProbeFtpException(ready.Code);
                    try
                    {
                        if (progress is null)
                            await source.CopyToAsync(upload.GetStream(), cancellationToken).ConfigureAwait(false);
                        else
                            uploaded = await CopyUploadWithProgressAsync(source, upload.GetStream(), length, progress, cancellationToken)
                                .ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        throw new ProbeFtpException(0);
                    }
                }

                var complete = await control.ReadReplyAsync(cancellationToken).ConfigureAwait(false);
                if (complete.Code is not (226 or 250))
                    throw new ProbeFtpException(complete.Code);
                if (progress is not null)
                    ReportUploadProgress(progress, uploaded, length);
                return complete.Code;
            }
            catch (ProbeFtpException ex) when (!storeStarted && attempt < 2 && !cancellationToken.IsCancellationRequested &&
                ex.Code is 0 or 421 or 425 or 426 or 450 or 451 or 452)
            {
                await Task.Delay(250 << attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask<long> CopyUploadWithProgressAsync(Stream source, NetworkStream destination, long length,
        IProgress<(long Received, long? Total)> progress, CancellationToken cancellationToken)
    {
        ReportUploadProgress(progress, 0, length);
        long uploaded = 0;
        long interval = Stopwatch.Frequency / 10;
        long nextReport = Stopwatch.GetTimestamp() + interval;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                uploaded += count;
                // Leave the final report to the successful FTP completion reply.
                if (uploaded >= length) continue;
                long now = Stopwatch.GetTimestamp();
                if (now < nextReport) continue;
                ReportUploadProgress(progress, uploaded, length);
                nextReport = now + interval;
            }
            return uploaded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ReportUploadProgress(IProgress<(long Received, long? Total)> progress, long uploaded, long length)
    {
        try { progress.Report((uploaded, length)); }
        catch (Exception ex) { Trace.TraceError("SmartCloud upload progress observer failed: {0}", ex.GetType().Name); }
    }

    private async Task<Control> OpenAsync(CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            if (_port == DefaultPort)
            {
                await client.ConnectAsync(_host, _port, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var addresses = await Dns.GetHostAddressesAsync(_host, cancellationToken).ConfigureAwait(false);
                var loopback = addresses.Where(IPAddress.IsLoopback).ToArray();
                if (loopback.Length == 0)
                    throw new ProbeFtpException(0);
                await client.ConnectAsync(loopback, _port, cancellationToken).ConfigureAwait(false);
            }

            var control = new Control(client);
            var greeting = await control.ReadReplyAsync(cancellationToken).ConfigureAwait(false);
            if (greeting.Code == 120)
                greeting = await control.ReadReplyAsync(cancellationToken).ConfigureAwait(false);
            greeting.Require(220);

            var login = await control.CommandAsync("USER", _user, cancellationToken).ConfigureAwait(false);
            if (login.Code == 331)
                login = await control.CommandAsync("PASS", _password, cancellationToken).ConfigureAwait(false);
            login.Require(230);
            (await control.CommandAsync("TYPE", "I", cancellationToken).ConfigureAwait(false)).Require(200);
            return control;
        }
        catch (SocketException)
        {
            client.Dispose();
            throw new ProbeFtpException(0);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<int> GetPassivePortAsync(Control control, CancellationToken cancellationToken)
    {
        var reply = await control.CommandAsync("EPSV", null, cancellationToken).ConfigureAwait(false);
        if (reply.Code == 229)
            return ParseEpsvPort(reply);
        if (reply.Code is not (500 or 501 or 502 or 504 or 522))
            throw new ProbeFtpException(reply.Code);

        reply = await control.CommandAsync("PASV", null, cancellationToken).ConfigureAwait(false);
        reply.Require(227);
        return ParsePasvPort(reply);
    }

    private static int ParseEpsvPort(Reply reply)
    {
        ReadOnlySpan<byte> payload = reply.Payload.Span;
        int start = payload.IndexOf((byte)'(');
        if (start >= 0)
        {
            var tuple = payload[(start + 1)..];
            if (tuple.Length >= 6 && tuple[0] is >= 33 and <= 126 && tuple[1] == tuple[0] && tuple[2] == tuple[0])
            {
                int end = tuple[4..].IndexOf(stackalloc byte[] { tuple[0], (byte)')' });
                if (end >= 0 && ushort.TryParse(tuple.Slice(3, end + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) && port != 0)
                    return port;
            }
        }

        throw new ProbeFtpException(reply.Code);
    }

    private static int ParsePasvPort(Reply reply)
    {
        ReadOnlySpan<byte> payload = reply.Payload.Span;
        int start = payload.IndexOf((byte)'(');
        if (start >= 0)
        {
            payload = payload[(start + 1)..];
            int end = payload.IndexOf((byte)')');
            if (end < 0)
                throw new ProbeFtpException(reply.Code);
            payload = payload[..end];
        }
        else
        {
            // Some FTP servers omit the parentheses around the tuple.
            start = payload.IndexOfAnyInRange((byte)'0', (byte)'9');
            if (start < 0)
                throw new ProbeFtpException(reply.Code);
            payload = payload[start..];
            int end = 0;
            while (end < payload.Length && (payload[end] is (>= (byte)'0' and <= (byte)'9') or (byte)','))
                end++;
            payload = payload[..end];
        }

        int count = 0;
        int port = 0;
        foreach (Range field in payload.Split((byte)','))
        {
            if (!byte.TryParse(payload[field], NumberStyles.None, CultureInfo.InvariantCulture, out byte value))
                throw new ProbeFtpException(reply.Code);
            if (++count is 5 or 6)
                port = port * 256 + value;
        }
        if (count != 6 || port == 0)
            throw new ProbeFtpException(reply.Code);
        return port;
    }

    private static void ValidatePath(string path)
    {
        if (path is { Length: >= 46 and <= 55 } && path.StartsWith("file/", StringComparison.Ordinal) &&
            path[11] == '/' && path[44] == '.' && !path.AsSpan(45).ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789"))
        {
            var month = path.AsSpan(5, 6);
            if (!month.ContainsAnyExceptInRange('0', '9') && !month[..4].SequenceEqual("0000") &&
                (month[4] == '0' && month[5] != '0' || month[4] == '1' && month[5] <= '2') &&
                !path.AsSpan(12, 32).ContainsAnyExcept("0123456789abcdef"))
                return;
        }
        throw new ArgumentException("Invalid FTP content-addressed storage path.", nameof(path));
    }

    private static async ValueTask WriteAsync(NetworkStream stream, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        try
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            throw new ProbeFtpException(0);
        }
    }

    // Payload is borrowed from the control buffer and is valid until the next reply is read.
    private readonly record struct Reply(int Code, ReadOnlyMemory<byte> Payload)
    {
        public void Require(int code)
        {
            if (Code != code)
                throw new ProbeFtpException(Code);
        }
    }

    private sealed class Control(TcpClient client) : IDisposable
    {
        private const int MaxReplyLines = 32;
        private readonly NetworkStream _stream = client.GetStream();
        private readonly byte[] _buffer = new byte[4096]; // Maximum line length including CRLF.
        private int _start;
        private int _end;

        public IPAddress PeerAddress => ((IPEndPoint)client.Client.RemoteEndPoint!).Address;

        public async ValueTask<Reply> CommandAsync(string command, string? argument, CancellationToken cancellationToken)
        {
            int length = command.Length + (argument is null ? 0 : 1 + Encoding.UTF8.GetByteCount(argument));
            var bytes = new byte[length + 2];
            Encoding.ASCII.GetBytes(command.AsSpan(), bytes);
            if (argument is not null)
            {
                bytes[command.Length] = (byte)' ';
                Encoding.UTF8.GetBytes(argument.AsSpan(), bytes.AsSpan(command.Length + 1));
            }
            bytes[^2] = (byte)'\r';
            bytes[^1] = (byte)'\n';
            await WriteAsync(_stream, bytes, cancellationToken).ConfigureAwait(false);
            return await ReadReplyAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<Reply> ReadReplyAsync(CancellationToken cancellationToken)
        {
            var line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
            int code = ReadCode(line.Span);
            if (code == 0)
                throw new ProbeFtpException(0);
            if (line.Length == 3)
                return new Reply(code, default);
            if (line.Span[3] == (byte)' ')
                return new Reply(code, line[4..]);
            if (line.Span[3] != (byte)'-')
                throw new ProbeFtpException(0);

            for (int i = 1; i < MaxReplyLines; i++)
            {
                line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line.Length >= 4 && line.Span[3] == (byte)' ' && ReadCode(line.Span) == code)
                    return new Reply(code, line[4..]);
            }
            throw new ProbeFtpException(code);
        }

        private async ValueTask<ReadOnlyMemory<byte>> ReadLineAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int scan = _start;
            while (true)
            {
                int offset = _buffer.AsSpan(scan, _end - scan).IndexOf((byte)'\n');
                if (offset >= 0)
                {
                    int newline = scan + offset;
                    if (newline == _start || _buffer[newline - 1] != (byte)'\r')
                        throw new ProbeFtpException(0);
                    var line = _buffer.AsMemory(_start, newline - _start - 1);
                    _start = newline + 1;
                    return line;
                }

                if (_start != 0)
                {
                    _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                    _end -= _start;
                    _start = 0;
                }
                if (_end == _buffer.Length)
                    throw new ProbeFtpException(0);
                scan = _end;

                int read;
                try
                {
                    read = await _stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    throw new ProbeFtpException(0);
                }
                if (read == 0)
                    throw new ProbeFtpException(0);
                _end += read;
            }
        }

        private static int ReadCode(ReadOnlySpan<byte> line) =>
            line.Length >= 3 && line[0] is >= (byte)'1' and <= (byte)'5' &&
            !line.Slice(1, 2).ContainsAnyExceptInRange((byte)'0', (byte)'9')
                ? (line[0] - '0') * 100 + (line[1] - '0') * 10 + line[2] - '0'
                : 0;

        public void Dispose() => client.Dispose();
    }
}

internal sealed class ProbeFtpException(int code) : Exception(code == 0
    ? "FTP transport or reply framing failed."
    : $"FTP operation failed (code {code.ToString(CultureInfo.InvariantCulture)}).")
{
    public int Code { get; } = code;
}
