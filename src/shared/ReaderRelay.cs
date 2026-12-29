using System.Buffers.Binary;
using System.Text.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Archive.Shared;

public static class ReaderRelay
{
    // A single serialized sample keeps the aggregate and live counters on the same publication.
    internal static ReadOnlyMemory<byte> StatusFrame(IArchiveReader reader)
    {
        var status = reader.Status;
        if (reader is IRevalidationReader { Revalidation.Running: true } active)
        {
            var job = active.Revalidation.Status;
            status = status with { Activity = ReaderActivity.Revalidating,
                Progress = new("Revalidate-" + job.Scope, job.Completed, job.Total, job.StartedAt) };
        }
        string? counters = null;
        try { counters = (reader as ILiveArchiveReader)?.Diagnostics(); }
        catch (Exception e) when (e is System.Data.Common.DbException or IOException or InvalidDataException)
        {
            // Retry statistics are optional. A failed counter query must not disconnect IMAP.
        }

        byte[] Encode(ReaderStatus snapshot, string? diagnostics) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                Version = 1, reader.Info, Status = snapshot, Diagnostics = diagnostics
            }, JsonSerializerOptions.Web);

        var data = Encode(status, counters);
        if (data.Length > 1024 && counters != null) data = Encode(status, null);
        if (data.Length > 1024 && status.Progress != null) data = Encode(status with { Progress = null }, null);
        return data.Length <= 1024 ? data : default;
    }

    public static async Task RunAsync(IArchiveReader mailbox, string home, int port, bool reconnect)
    {
        var live = mailbox as ILiveArchiveReader;
        var job = (mailbox as IRevalidationReader)?.Revalidation;

        async ValueTask CheckSnapshotAsync()
        {
            if (live == null && job?.Next() is uint uid)
            {
                var data = await FetchSafelyAsync(job.Status.Validity, uid);
                job.Complete(uid, data.IsEmpty ? CheckResult.Failed : CheckResult.Verified);
            }
        }
        using var server = X509Certificate2.CreateFromPem(File.ReadAllText($"{home}/server/cert.pem"));
        using var reader = X509Certificate2.CreateFromPemFile($"{home}/reader.pem", $"{home}/reader.key");
        int retryMs = 500;
        string stage = "connect";
        var timer = new System.Diagnostics.Stopwatch();
        while (true)
        {
            try { await ServeRelayAsync(); }
            catch (Exception error) when (reconnect && (error is IOException or SocketException or AuthenticationException or OperationCanceledException))
            {
                Console.Error.WriteLine($"stage={stage} elapsed_ms={timer.ElapsedMilliseconds} error={error.GetType().Name} retry_ms={retryMs}");
                await Task.Delay(retryMs);
                retryMs = Math.Min(8000, retryMs * 2);
            }
        }

        static void Schedule(ILiveArchiveReader live, uint? foreground)
        {
            try { live.Schedule(foreground); }
            catch (Exception e) when (e is IOException or InvalidDataException or FormatException or
                System.Data.Common.DbException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"stage=retry error={e.GetType().Name}");
            }
        }

        async ValueTask<ReadOnlyMemory<byte>> FetchSafelyAsync(uint validity, uint uid)
        {
            try { return await mailbox.FetchAsync(validity, uid); }
            catch (Exception error) when (error is IOException or InvalidDataException or FormatException or
                System.Data.Common.DbException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"stage=fetch error={error.GetType().Name}");
                return default;
            }
        }

        async Task ServeRelayAsync()
        {
            using var client = new TcpClient { NoDelay=true };
            stage = "connect";
            timer.Restart();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync("127.0.0.1", port, timeout.Token);
            Console.Error.WriteLine($"stage=connect elapsed_ms={timer.ElapsedMilliseconds}");
            stage = "tls";
            timer.Restart();
            using var stream = new SslStream(client.GetStream(),false,(_, peer, _, _) =>
                peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(server.RawData) &&
                DateTime.Now >= server.NotBefore && DateTime.Now <= server.NotAfter);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost = "localhost", ClientCertificates = [reader], EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, timeout.Token);
            Console.Error.WriteLine($"stage=tls elapsed_ms={timer.ElapsedMilliseconds}");
            stage = "rpc";
            timer.Restart();
            Console.Error.WriteLine("Reader connected. Keep this process running.");
            // IndexAsync returns the same immutable buffer until a generation changes.
            byte[]? sentIndex = null;
            ReadOnlyMemory<byte> sentIssues = default;
            byte[] unchanged = [1];
            // Distinguish protocol 2 from the legacy one-byte ping reply.
            byte[] ready = [0x82];
            bool detailed = false, progress = false;
            byte[] degraded = [0x83];
            var request = new byte[8];
            var frame = new byte[16*1024];
            while (true)
            {
                using (var idle = new CancellationTokenSource())
                {
                    if (reconnect) idle.CancelAfter(TimeSpan.FromMinutes(3));
                    var read = stream.ReadExactlyAsync(request, idle.Token).AsTask();
                    if (live != null || job?.Running == true)
                    {
                        do
                        {
                            if (!read.IsCompleted) await Task.WhenAny(read, Task.Delay(1000, idle.Token));
                            if (idle.IsCancellationRequested) break;
                            if (!read.IsCompleted)
                            {
                                if (live != null) Schedule(live, null);
                                else await CheckSnapshotAsync();
                            }
                        } while (!read.IsCompleted);
                    }
                    await read;
                }
                retryMs = 500;
                uint validity = BinaryPrimitives.ReadUInt32BigEndian(request);
                uint uid = BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(4));
                // Index and heartbeat requests can publish a replacement generation.
                // Dispatch their retries after publication so they use the new mappings.
                bool publishes = validity == 0 && uid <= 2;
                bool control = validity == 0 && uid is >= 9 and <= 15;
                if (!publishes && !control && live is not null)
                    Schedule(live, validity == live.Validity ? uid : null);
                ReadOnlyMemory<byte> response;
                uint flags = 0;
                if (validity == 0 && uid == 2)
                {
                    response = live?.Degraded == true ? degraded : ready;
                }
                else if (control)
                {
                    bool accepted = false;
                    if (sentIndex != null && job != null)
                    {
                        try { accepted = job.Control((RevalidationCommand)uid); }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or
                            UnauthorizedAccessException or System.Data.Common.DbException)
                        {
                            Console.Error.WriteLine($"stage=revalidate error={ex.GetType().Name}");
                        }
                    }
                    response = JsonSerializer.SerializeToUtf8Bytes(new { accepted, job = job?.Status }, JsonSerializerOptions.Web);
                }
                else if (validity == 0 && uid == 8)
                {
                    response = sentIndex == null ? default : StatusFrame(mailbox);
                }
                else if (validity == 0 && uid == 7 && live is not null)
                {
                    // Pin the response to this connection's last index even
                    // if a heartbeat has since advanced the mailbox.
                    response = sentIssues;
                }
                else if (validity == 0 && uid == 5 && live is not null)
                {
                    response = System.Text.Encoding.ASCII.GetBytes(live.Diagnostics());
                }
                else if (validity == 0 && uid == 6 && live is not null)
                {
                    progress = true;
                    response = ready;
                }
                else if (validity == 0 && uid == 4 && live is not null)
                {
                    detailed = true;
                    response = ready;
                }
                else if (validity == 0 && uid == 3 && live is not null)
                {
                    response = System.Text.Encoding.ASCII.GetBytes(live.RetryStatus());
                }
                else if (validity == 0 && uid <= 1)
                {
                    var current = await mailbox.IndexAsync();
                    response = uid == 1 && ReferenceEquals(sentIndex,current) ? unchanged : current;
                    sentIndex = current;
                    if (live is not null) sentIssues = live.IssueFrame;
                }
                else
                {
                    var fetch = FetchSafelyAsync(validity, uid);
                    if (progress && !fetch.IsCompleted)
                    {
                        var work = fetch.AsTask();
                        // A broken progress write must end the session. Wait for the
                        // sole ledger owner before accepting requests on another relay.
                        try
                        {
                            using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(2));
                            while (!work.IsCompleted)
                            {
                                var tick = ticks.WaitForNextTickAsync().AsTask();
                                if (await Task.WhenAny(work, tick) == work) break;
                                BinaryPrimitives.WriteUInt32BigEndian(frame,
                                    live?.Degraded == true ? 0x40000083u : 0x40000082u);
                                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                                await stream.WriteAsync(frame.AsMemory(0, 4), deadline.Token);
                            }
                        }
                        finally { response = await work; }
                    }
                    else response = await fetch;
                    if (!response.IsEmpty)
                    {
                        // Protocol 2 binds exact wire length and SHA-256 even for a pinned unresolved view.
                        BinaryPrimitives.WriteUInt32BigEndian(frame, checked((uint)response.Length + 32));
                        System.Security.Cryptography.SHA256.HashData(response.Span, frame.AsSpan(4,32));
                        using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
                        await stream.WriteAsync(frame.AsMemory(0,36), writeTimeout.Token);
                        await stream.WriteAsync(response, writeTimeout.Token);
                        continue;
                    }
                    if (live is not null)
                    {
                        response = live.FailureFrame;
                        if (detailed && live.FailureDetails.Length is > 0 and <= 4096)
                        {
                            flags = 0x80000000;
                            response = live.FailureDetails;
                        }
                    }
                }
                using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
                BinaryPrimitives.WriteUInt32BigEndian(frame, flags | (uint)response.Length);
                if (response.Length <= frame.Length-4)
                {
                    response.CopyTo(frame.AsMemory(4));
                    try { await stream.WriteAsync(frame.AsMemory(0,response.Length+4), sendTimeout.Token); }
                    finally { Array.Clear(frame,4,response.Length); }
                }
                else
                {
                    await stream.WriteAsync(frame.AsMemory(0,4), sendTimeout.Token);
                    await stream.WriteAsync(response, sendTimeout.Token);
                }
                // Advance due catalog work even between syncs. Acknowledge the
                // heartbeat first and keep publication on the single RPC owner.
                if (publishes && live is not null)
                {
                    if (uid == 2) await mailbox.IndexAsync();
                    Schedule(live, null);
                }
                else if (live == null) await CheckSnapshotAsync();
                else if (control) Schedule(live, null);
            }
        }
    }
}
