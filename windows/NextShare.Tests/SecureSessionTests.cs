using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using NextShare.Core.Networking;
using NextShare.Core.Protocol;
using NextShare.Core.Security;

[TestClass]
public sealed class SecureSessionTests
{
    [TestMethod]
    public void CertificateContainsPemAndSha256Fingerprint()
    {
        using var certificate = EphemeralServerCertificate.Create();

        Assert.Contains("BEGIN CERTIFICATE", certificate.Pem);
        Assert.AreEqual(64, certificate.Fingerprint.Length);
        Assert.IsTrue(certificate.Fingerprint.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f'));
    }

    [TestMethod]
    public async Task TlsHandshakeAndSyntheticAckUsePinnedCertificate()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acknowledged = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.SyntheticAcknowledged += (probeId, elapsedMs) => acknowledged.TrySetResult(elapsedMs);

        await using var client = await TestClient.ConnectAsync(server, timeout.Token);
        uint probeId = await server.SendSyntheticAsync(timeout.Token);
        ProtocolMessage synthetic = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Synthetic, synthetic.Type);
        Assert.AreEqual(probeId, synthetic.Payload.GetProperty("probeId").GetUInt32());

        await client.SendAsync(ProtocolMessageTypes.SyntheticAck, 2, new { probeId }, timeout.Token);
        double elapsedMs = await acknowledged.Task.WaitAsync(timeout.Token);
        Assert.IsGreaterThanOrEqualTo(0, elapsedMs);
    }

    [TestMethod]
    public async Task ServerHeartbeatProducesPing()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);

        ProtocolMessage ping = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Ping, ping.Type);
        Assert.IsGreaterThan(0, ping.Payload.GetProperty("sentAt").GetInt64());

        await client.SendAsync(ProtocolMessageTypes.Pong, 2,
            new { sentAt = ping.Payload.GetProperty("sentAt").GetInt64() }, timeout.Token);
    }

    [TestMethod]
    public async Task DuplicateSequenceClosesSession()
    {
        await using var server = CreateServer();
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StatusChanged += status =>
        {
            if (status.Contains("invalid_sequence", StringComparison.Ordinal))
            {
                closed.TrySetResult(status);
            }
        };
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);

        await client.SendAsync(ProtocolMessageTypes.SyntheticAck, 1, new { probeId = 1 }, timeout.Token);

        string reason = await closed.Task.WaitAsync(timeout.Token);
        Assert.Contains("invalid_sequence", reason);
    }

    [TestMethod]
    public async Task HarmonyKeyboardAndReleaseAllAreAcknowledged()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var observed = new List<string>();
        server.RemoteInputReceived += message =>
        {
            observed.Add(message.Type);
            return 0;
        };
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);

        await client.SendAsync(ProtocolMessageTypes.Key, 2,
            new { eventId = 901, keyCode = 4, action = 1 }, timeout.Token);
        ProtocolMessage inputAck = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.InputAck, inputAck.Type);
        Assert.AreEqual(901U, inputAck.Payload.GetProperty("eventId").GetUInt32());
        Assert.AreEqual(0, inputAck.Payload.GetProperty("result").GetInt32());

        await client.SendAsync(ProtocolMessageTypes.Control, 3,
            new { eventId = 902, command = "releaseAll" }, timeout.Token);
        ProtocolMessage controlAck = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.ControlAck, controlAck.Type);
        Assert.AreEqual(902U, controlAck.Payload.GetProperty("eventId").GetUInt32());
        Assert.AreEqual(0, controlAck.Payload.GetProperty("result").GetInt32());
        CollectionAssert.AreEqual(new[] { ProtocolMessageTypes.Key, ProtocolMessageTypes.Control }, observed);
    }

    [TestMethod]
    public async Task HarmonyInjectionFailureIsReturnedToSender()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        server.RemoteInputReceived += _ => 401;
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);

        await client.SendAsync(ProtocolMessageTypes.Key, 2,
            new { eventId = 903, keyCode = 4, action = 1 }, timeout.Token);
        ProtocolMessage inputAck = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.InputAck, inputAck.Type);
        Assert.AreEqual(903U, inputAck.Payload.GetProperty("eventId").GetUInt32());
        Assert.AreEqual(401, inputAck.Payload.GetProperty("result").GetInt32());
    }

    [TestMethod]
    public async Task KeyboardInputAckIncludesResultAndRoundTrip()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acknowledged = new TaskCompletionSource<(uint EventId, int Result, double ElapsedMs)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        server.InputAcknowledged += (eventId, result, elapsedMs) =>
            acknowledged.TrySetResult((eventId, result, elapsedMs));

        await using var client = await TestClient.ConnectAsync(server, timeout.Token);
        Task<InputAcknowledgement> inputTask = server.SendKeyAsync(4, 1, timeout.Token);
        byte[] key = await client.ReadPayloadAsync(timeout.Token);
        Assert.AreEqual(ProtocolCodec.InputFrameMarker, key[0]);
        Assert.AreEqual(ProtocolCodec.InputKind.Key, key[1]);
        uint eventId = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(2));
        Assert.AreEqual((byte)0, key[6]);
        Assert.AreEqual(4, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(key.AsSpan(7)));
        Assert.AreEqual((byte)1, key[9]);

        await client.SendAsync(ProtocolMessageTypes.InputAck, 2,
            new { eventId, result = 0 }, timeout.Token);
        var ack = await acknowledged.Task.WaitAsync(timeout.Token);
        InputAcknowledgement input = await inputTask.WaitAsync(timeout.Token);
        Assert.AreEqual(eventId, ack.EventId);
        Assert.AreEqual(eventId, input.EventId);
        Assert.AreEqual(0, ack.Result);
        Assert.AreEqual(0, input.Result);
        Assert.IsGreaterThanOrEqualTo(0, ack.ElapsedMs);
    }

    [TestMethod]
    public async Task KeyboardCombinationPreservesNeutralHidSequence()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);
        var events = new (int KeyCode, int Action)[]
        {
            (224, 1), (225, 1), (4, 1), (4, 2), (225, 2), (224, 2)
        };

        for (int index = 0; index < events.Length; index++)
        {
            Task<InputAcknowledgement> inputTask = server.SendKeyAsync(
                events[index].KeyCode, events[index].Action, timeout.Token);
            byte[] key = await client.ReadPayloadAsync(timeout.Token);
            Assert.AreEqual(ProtocolCodec.InputKind.Key, key[1]);
            Assert.AreEqual(events[index].KeyCode,
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(key.AsSpan(7)));
            Assert.AreEqual((byte)events[index].Action, key[9]);
            uint eventId = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(2));
            await client.SendAsync(ProtocolMessageTypes.InputAck, (uint)(index + 2),
                new { eventId, result = 0 }, timeout.Token);
            InputAcknowledgement acknowledgement = await inputTask.WaitAsync(timeout.Token);
            Assert.AreEqual(eventId, acknowledgement.EventId);
            Assert.AreEqual(0, acknowledgement.Result);
        }

        Task<InputAcknowledgement> releaseTask = server.SendReleaseAllAsync(timeout.Token);
        ProtocolMessage control = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Control, control.Type);
        Assert.AreEqual("releaseAll", control.Payload.GetProperty("command").GetString());
        uint releaseId = control.Payload.GetProperty("eventId").GetUInt32();
        await client.SendAsync(ProtocolMessageTypes.ControlAck, 8, new { eventId = releaseId, result = 0 },
            timeout.Token);
        Assert.AreEqual(0, (await releaseTask.WaitAsync(timeout.Token)).Result);
    }

    [TestMethod]
    public async Task ReleaseAllWaitsForActualControlAcknowledgement()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);

        Task<InputAcknowledgement> releaseTask = server.SendReleaseAllAsync(timeout.Token);
        ProtocolMessage control = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Control, control.Type);
        Assert.AreEqual("releaseAll", control.Payload.GetProperty("command").GetString());
        uint eventId = control.Payload.GetProperty("eventId").GetUInt32();
        await client.SendAsync(ProtocolMessageTypes.ControlAck, 2, new { eventId, result = 0 }, timeout.Token);

        InputAcknowledgement acknowledgement = await releaseTask.WaitAsync(timeout.Token);
        Assert.AreEqual(eventId, acknowledgement.EventId);
        Assert.AreEqual(0, acknowledgement.Result);
        Assert.IsGreaterThanOrEqualTo(0, acknowledgement.ElapsedMs);
    }

    [TestMethod]
    public async Task ReleaseAllStopsWaitingWhenPeerDisconnects()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = await TestClient.ConnectAsync(server, timeout.Token);

        Task<InputAcknowledgement> releaseTask = server.SendReleaseAllAsync(timeout.Token);
        ProtocolMessage control = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Control, control.Type);
        await client.DisposeAsync();

        await Assert.ThrowsExactlyAsync<IOException>(async () => await releaseTask.WaitAsync(timeout.Token));
    }

    [TestMethod]
    public async Task ReleaseAllHonorsCallerCancellation()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Task<InputAcknowledgement> releaseTask = server.SendReleaseAllAsync(cancelled.Token);
        ProtocolMessage control = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Control, control.Type);
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await releaseTask);
    }

    [TestMethod]
    public async Task LateCloseFromPreviousSessionDoesNotDisconnectReplacement()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int disconnections = 0;
        var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ConnectionChanged += connected =>
        {
            if (!connected)
            {
                Interlocked.Increment(ref disconnections);
                disconnected.TrySetResult(true);
            }
        };
        var first = await TestClient.ConnectAsync(server, timeout.Token);
        var sessionField = typeof(PairingServer).GetField("session",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var previousSession = (SecureSession)sessionField.GetValue(server)!;
        await first.DisposeAsync();
        await disconnected.Task.WaitAsync(timeout.Token);

        await using var second = await TestClient.ConnectAsync(server, timeout.Token);
        int disconnectionsBeforeLateClose = Volatile.Read(ref disconnections);
        Task<InputAcknowledgement> releaseTask = server.SendReleaseAllAsync(timeout.Token);
        ProtocolMessage control = await second.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Control, control.Type);
        uint eventId = control.Payload.GetProperty("eventId").GetUInt32();
        var onSessionClosed = typeof(PairingServer).GetMethod("OnSessionClosed",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        onSessionClosed.Invoke(server, [previousSession, "delayed old close"]);
        await second.SendAsync(ProtocolMessageTypes.ControlAck, 2, new { eventId, result = 0 }, timeout.Token);

        InputAcknowledgement acknowledgement = await releaseTask.WaitAsync(timeout.Token);
        Assert.AreEqual(0, acknowledgement.Result);
        Assert.AreEqual(disconnectionsBeforeLateClose, Volatile.Read(ref disconnections));
    }

    [TestMethod]
    public async Task WrongPinIsRejected()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string wrongPin = server.PinCode == "000000" ? "000001" : "000000";

        ProtocolException exception = await Assert.ThrowsExactlyAsync<ProtocolException>(() =>
            TestClient.ConnectAsync(server, timeout.Token, wrongPin));
        Assert.AreEqual("pin_rejected", exception.Code);
    }

    [TestMethod]
    public async Task ClipboardWorksBothWaysWithoutClosingSession()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ClipboardReceived += text => received.TrySetResult(text);
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);

        await server.SendClipboardAsync("Windows → 鸿蒙", timeout.Token);
        ProtocolMessage outbound = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Clipboard, outbound.Type);
        Assert.AreEqual("Windows → 鸿蒙", ClipboardText.Decode(outbound.Payload));

        await client.SendAsync(ProtocolMessageTypes.Clipboard, 2,
            ClipboardText.Encode("鸿蒙 → Windows"), timeout.Token);
        Assert.AreEqual("鸿蒙 → Windows", await received.Task.WaitAsync(timeout.Token));

        ProtocolMessage heartbeat = await client.ReadAsync(timeout.Token);
        Assert.AreEqual(ProtocolMessageTypes.Ping, heartbeat.Type);
    }

    [TestMethod]
    public async Task SavedCredentialResumesWithoutPin()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var disconnects = TrackDisconnects(server);
        var resumed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StatusChanged += status =>
        {
            if (status.Contains("重连凭据", StringComparison.Ordinal))
            {
                resumed.TrySetResult(status);
            }
        };

        var first = await TestClient.ConnectAsync(server, timeout.Token);
        string credential = first.Credential ?? throw new AssertFailedException("pairResult 未下发重连凭据。");
        await first.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        await using var second = await TestClient.ResumeAsync(server, timeout.Token, credential);
        Assert.AreEqual(credential, second.Credential);
        Assert.AreEqual(server.Fingerprint, second.Fingerprint);

        // 状态流里必须真的走到 resume 分支，而不是又走了一遍 PIN。
        await resumed.Task.WaitAsync(timeout.Token);
    }

    [TestMethod]
    public async Task ResumeProofIsBoundToPerSessionNonce()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var disconnects = TrackDisconnects(server);

        var pinSession = await TestClient.ConnectAsync(server, timeout.Token);
        string credential = pinSession.Credential!;
        await pinSession.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        string? capturedProof = null;
        var resumed = await TestClient.ResumeAsync(server, timeout.Token, credential,
            nonce => capturedProof = PairingCredential.ComputeProof(credential, nonce));
        Assert.IsFalse(string.IsNullOrEmpty(capturedProof), "应捕获到本次挑战对应的 proof。");
        await resumed.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        // 把上一次的 proof 原样重放：nonce 每次重新生成，必须被拒。
        ProtocolException exception = await Assert.ThrowsExactlyAsync<ProtocolException>(() =>
            TestClient.ResumeAsync(server, timeout.Token, credential, _ => capturedProof!));
        Assert.AreEqual("credential_rejected", exception.Code);
    }

    [TestMethod]
    public async Task PinPairingRotatesCredentialAndInvalidatesPreviousOne()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var disconnects = TrackDisconnects(server);

        var first = await TestClient.ConnectAsync(server, timeout.Token);
        string original = first.Credential!;
        await first.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        var second = await TestClient.ConnectAsync(server, timeout.Token);
        string rotated = second.Credential!;
        Assert.AreNotEqual(original, rotated, "再次 PIN 配对必须轮换重连凭据。");
        await second.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        ProtocolException exception = await Assert.ThrowsExactlyAsync<ProtocolException>(() =>
            TestClient.ResumeAsync(server, timeout.Token, original));
        Assert.AreEqual("credential_rejected", exception.Code);

        await using var third = await TestClient.ResumeAsync(server, timeout.Token, rotated);
        Assert.AreEqual(rotated, third.Credential);
    }

    [TestMethod]
    public async Task ResumeSurvivesServerRestartThroughPersistedGrant()
    {
        string grantPath = CreateTemporaryGrantPath();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string credential;
        string fingerprint;

        await using (var first = new PairingServer(new PairingGrantStore(grantPath)))
        {
            first.Start(0);
            await using var client = await TestClient.ConnectAsync(first, timeout.Token);
            credential = client.Credential!;
            fingerprint = first.Fingerprint;
        }

        Assert.IsTrue(File.Exists(grantPath), "配对成功后应把重连凭据持久化。");
        string stored = File.ReadAllText(grantPath);
        Assert.IsFalse(stored.Contains(credential, StringComparison.Ordinal), "重连凭据不得以明文落盘。");

        await using (var second = new PairingServer(new PairingGrantStore(grantPath)))
        {
            second.Start(0);
            Assert.AreEqual(fingerprint, second.Fingerprint, "服务端证书应复用，否则指纹绑定的凭据必然失效。");

            await using var client = await TestClient.ResumeAsync(second, timeout.Token, credential);
            Assert.AreEqual(credential, client.Credential);
        }
    }

    [TestMethod]
    public async Task ResumeFailureFallsBackToPinInSameConnection()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var disconnects = TrackDisconnects(server);
        var fallbackObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StatusChanged += status =>
        {
            if (status.Contains("回落到 PIN", StringComparison.Ordinal))
            {
                fallbackObserved.TrySetResult(true);
            }
        };

        var first = await TestClient.ConnectAsync(server, timeout.Token);
        await first.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        // 拿一枚服务端不认识的凭据重连，同时带上正确的 PIN。
        string staleCredential = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var recovered = await TestClient.ResumeWithPinFallbackAsync(server, timeout.Token, staleCredential,
            server.PinCode);
        await fallbackObserved.Task.WaitAsync(timeout.Token);

        string issued = recovered.Credential
            ?? throw new AssertFailedException("回落后应签发新的重连凭据。");
        Assert.AreNotEqual(staleCredential, issued);
        Assert.AreEqual(server.Fingerprint, recovered.Fingerprint);
        await recovered.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        // 回落签发的新凭据必须可以直接用于免 PIN 重连。
        await using var resumed = await TestClient.ResumeAsync(server, timeout.Token, issued);
        Assert.AreEqual(issued, resumed.Credential);
    }

    [TestMethod]
    public async Task ResumeFailureWithoutPinIsReportedAsCredentialRejected()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var disconnects = TrackDisconnects(server);

        var first = await TestClient.ConnectAsync(server, timeout.Token);
        await first.DisposeAsync();
        await disconnects.WaitAsync(timeout.Token);

        string staleCredential = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        ProtocolException exception = await Assert.ThrowsExactlyAsync<ProtocolException>(() =>
            TestClient.ResumeAsync(server, timeout.Token, staleCredential));
        Assert.AreEqual("credential_rejected", exception.Code);

        // 拒绝之后服务端仍应能接受新的 PIN 配对。
        await using var recovered = await TestClient.ConnectAsync(server, timeout.Token);
        Assert.IsNotNull(recovered.Credential);
    }

    [TestMethod]
    public async Task QueuedMouseMoveIsSilentAndDoesNotWaitForAck()
    {
        await using var server = CreateServer();
        server.Start(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await TestClient.ConnectAsync(server, timeout.Token);

        // 连续移动走 fire-and-forget：不等回执，并显式标记 silent 让对端也不回执。
        // 用整数位移，避免 Math.Round 的银行家舍入影响断言。
        server.QueueMouseMove(4, -3);
        byte[] move = await client.ReadPayloadAsync(timeout.Token);
        Assert.AreEqual(ProtocolCodec.InputKind.MouseMove, move[1]);
        Assert.AreEqual((byte)1, move[6], "移动帧应标记 silent，对端据此不回执");
        Assert.AreEqual(4, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(move.AsSpan(7)));
        Assert.AreEqual(-3, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(move.AsSpan(11)));

        // 不回执也不影响后续交互：按键照常收到并拿到回执。
        Task<InputAcknowledgement> keyTask = server.SendKeyAsync(4, 1, timeout.Token);
        byte[] key = await client.ReadPayloadAsync(timeout.Token);
        Assert.AreEqual(ProtocolCodec.InputKind.Key, key[1]);
        uint eventId = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(2));
        await client.SendAsync(ProtocolMessageTypes.InputAck, 2, new { eventId, result = 0 }, timeout.Token);

        Assert.AreEqual(0, (await keyTask.WaitAsync(timeout.Token)).Result);
    }

    /// <summary>把每次会话断开转成可 await 的信号，避免重连太快撞上"拒绝并发客户端"。</summary>
    private static DisconnectTracker TrackDisconnects(PairingServer server)
    {
        return new DisconnectTracker(server);
    }

    /// <summary>订阅 ConnectionChanged，Dispose 时解绑。不能提前释放信号量：服务端
    /// 的 StopAsync 在测试收尾时还会再触发一次断开回调。</summary>
    private sealed class DisconnectTracker : IDisposable
    {
        private readonly PairingServer server;
        private readonly Action<bool> handler;
        private readonly SemaphoreSlim signal = new(0);

        internal DisconnectTracker(PairingServer server)
        {
            this.server = server;
            handler = connected =>
            {
                if (!connected)
                {
                    signal.Release();
                }
            };
            server.ConnectionChanged += handler;
        }

        internal Task WaitAsync(CancellationToken cancellationToken)
        {
            return signal.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
            server.ConnectionChanged -= handler;
        }
    }

    private readonly List<string> temporaryGrantFiles = [];

    private PairingServer CreateServer()
    {
        return new PairingServer(new PairingGrantStore(CreateTemporaryGrantPath()));
    }

    private string CreateTemporaryGrantPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"NextShare-test-grant-{Guid.NewGuid():N}.json");
        temporaryGrantFiles.Add(path);
        return path;
    }

    [TestCleanup]
    public void DeleteTemporaryGrants()
    {
        foreach (string path in temporaryGrantFiles)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        temporaryGrantFiles.Clear();
    }

    private sealed class TestClient : IAsyncDisposable
    {
        private readonly TcpClient client;
        private readonly SslStream tls;

        private const string PairingSession = "pairing";

        private TestClient(TcpClient client, SslStream tls, ProtocolMessage hello,
            string? credential, string fingerprint)
        {
            this.client = client;
            this.tls = tls;
            Hello = hello;
            Credential = credential;
            Fingerprint = fingerprint;
        }

        private ProtocolMessage Hello { get; }

        /// <summary>服务端在 pairResult 中下发的重连凭据。</summary>
        internal string? Credential { get; }

        internal string Fingerprint { get; }

        /// <summary>使用服务端 PIN 完成首次配对。</summary>
        internal static Task<TestClient> ConnectAsync(PairingServer server, CancellationToken cancellationToken,
            string? pin = null)
        {
            return PairAsync(server, cancellationToken, pin, resumeCredential: null, proofSelector: null);
        }

        /// <summary>用已保存的凭据免 PIN 重连。</summary>
        internal static Task<TestClient> ResumeAsync(PairingServer server, CancellationToken cancellationToken,
            string credential, Func<byte[], string>? proofSelector = null)
        {
            return PairAsync(server, cancellationToken, pin: null, resumeCredential: credential, proofSelector);
        }

        /// <summary>凭据失效时回落到 PIN：同一连接内完成第二次挑战。</summary>
        internal static Task<TestClient> ResumeWithPinFallbackAsync(PairingServer server,
            CancellationToken cancellationToken, string credential, string pin)
        {
            return PairAsync(server, cancellationToken, pin, resumeCredential: credential, proofSelector: null);
        }

        private static async Task<TestClient> PairAsync(PairingServer server, CancellationToken cancellationToken,
            string? pin, string? resumeCredential, Func<byte[], string>? proofSelector)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port, cancellationToken);
            client.NoDelay = true;
            var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
                certificate is not null && FingerprintOf(certificate) == server.Fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken);

            await ProtocolCodec.WriteFrameAsync(tls,
                ProtocolCodec.Encode(ProtocolMessageTypes.PairReady, PairingSession, 1,
                    new { device = "test-client", protocol = ProtocolCodec.CurrentVersion }), cancellationToken);
            ProtocolMessage challenge = await ProtocolCodec.ReadFrameAsync(tls, cancellationToken);
            Assert.AreEqual(ProtocolMessageTypes.PairChallenge, challenge.Type);
            byte[] nonce = Convert.FromBase64String(challenge.Payload.GetProperty("nonce").GetString()!);
            byte[] certificateDer = tls.RemoteCertificate!.GetRawCertData();

            byte[] response;
            if (resumeCredential is null)
            {
                string proof = PairingPin.ComputeProof(pin ?? server.PinCode, certificateDer, nonce);
                response = ProtocolCodec.Encode(ProtocolMessageTypes.PinProof, PairingSession, 2, new { proof });
            }
            else
            {
                string proof = proofSelector is null
                    ? PairingCredential.ComputeProof(resumeCredential, nonce)
                    : proofSelector(nonce);
                response = ProtocolCodec.Encode(ProtocolMessageTypes.PairResume, PairingSession, 2, new { proof });
            }

            await ProtocolCodec.WriteFrameAsync(tls, response, cancellationToken);

            ProtocolMessage pairResult = await ProtocolCodec.ReadFrameAsync(tls, cancellationToken);
            uint expectedSequence = 2;
            if (pairResult.Type == ProtocolMessageTypes.PairChallenge)
            {
                // 服务端拒绝了重连凭据，并在同一连接内再挑战一次，要求改用 PIN。
                Assert.AreEqual(2U, pairResult.Sequence);
                Assert.AreEqual("credential_rejected",
                    pairResult.Payload.GetProperty("previousFailure").GetString());
                if (pin is null)
                {
                    await tls.DisposeAsync();
                    client.Dispose();
                    throw new ProtocolException("credential_rejected", "重连凭据被拒绝，且没有可用于回落的 PIN。");
                }

                byte[] secondNonce = Convert.FromBase64String(pairResult.Payload.GetProperty("nonce").GetString()!);
                string fallbackProof = PairingPin.ComputeProof(pin, tls.RemoteCertificate!.GetRawCertData(),
                    secondNonce);
                await ProtocolCodec.WriteFrameAsync(tls,
                    ProtocolCodec.Encode(ProtocolMessageTypes.PinProof, PairingSession, 3,
                        new { proof = fallbackProof }), cancellationToken);
                pairResult = await ProtocolCodec.ReadFrameAsync(tls, cancellationToken);
                expectedSequence = 3;
            }

            Assert.AreEqual(ProtocolMessageTypes.PairResult, pairResult.Type);
            Assert.AreEqual(expectedSequence, pairResult.Sequence);
            if (!pairResult.Payload.GetProperty("accepted").GetBoolean())
            {
                string reason = pairResult.Payload.GetProperty("reason").GetString()!;
                await tls.DisposeAsync();
                client.Dispose();
                throw new ProtocolException(reason, "配对被拒绝。");
            }

            ProtocolMessage hello = await ProtocolCodec.ReadFrameAsync(tls, cancellationToken);
            Assert.AreEqual(ProtocolMessageTypes.Hello, hello.Type);
            string? credential = pairResult.Payload.TryGetProperty("credential", out JsonElement credentialElement)
                ? credentialElement.GetString()
                : null;
            string fingerprint = pairResult.Payload.GetProperty("fingerprint").GetString()!;
            var result = new TestClient(client, tls, hello, credential, fingerprint);
            await result.SendAsync(ProtocolMessageTypes.HelloAck, 1, new { device = "test-client" },
                cancellationToken);
            return result;
        }

        internal Task<ProtocolMessage> ReadAsync(CancellationToken cancellationToken)
        {
            return ProtocolCodec.ReadFrameAsync(tls, cancellationToken);
        }

        /// <summary>读取原始帧载荷：二进制键鼠帧不是 JSON，不能走 ReadFrameAsync。</summary>
        internal Task<byte[]> ReadPayloadAsync(CancellationToken cancellationToken)
        {
            return ProtocolCodec.ReadPayloadAsync(tls, cancellationToken);
        }

        internal Task SendAsync<T>(string type, uint sequence, T payload, CancellationToken cancellationToken)
        {
            return ProtocolCodec.WriteFrameAsync(tls,
                ProtocolCodec.Encode(type, Hello.Session, sequence, payload), cancellationToken);
        }

        private static string FingerprintOf(X509Certificate certificate)
        {
            return Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
        }

        public async ValueTask DisposeAsync()
        {
            await tls.DisposeAsync();
            client.Dispose();
        }
    }
}
