using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using MQTTnet;
using MQTTnet.Channel;
using MQTTnet.Formatter;
using P2SMonitor.Telemetry;

namespace P2SMonitor.Connection;

internal enum MonitorState { Connecting, Listening, Reconnecting, Unavailable }
internal enum MonitorIssue { CertificateRejected, AccessDenied, ReadInterrupted }

internal sealed record MonitorUpdate(MonitorState State, PrinterSnapshot? Snapshot = null,
    MonitorIssue? Issue = null, int RetrySeconds = 0);

internal sealed class PrinterMonitor(PrinterSettings settings)
{
    private const int MqttPort = 8883;
    private const int MaximumReportSize = 512 * 1024;
    private readonly string topic = $"device/{settings.Serial}/report";
    private volatile PrinterCommands? commands;

    public Task<CommandResult> SendAsync(PrinterAction action, PrinterSnapshot expected, CancellationToken stop) =>
        commands?.SendAsync(action, expected, stop) ?? Task.FromResult(CommandResult.Unavailable);

    public async Task WatchAsync(Action<MonitorUpdate> update, CancellationToken stop)
    {
        int failures = 0;
        var factory = new MqttClientFactory();
        while (!stop.IsCancellationRequested)
        {
            update(new MonitorUpdate(MonitorState.Connecting));
            try
            {
                await SubscribeAsync(factory, update, snapshot =>
                {
                    Interlocked.Exchange(ref failures, 0);
                    update(new MonitorUpdate(MonitorState.Listening, snapshot));
                }, stop).ConfigureAwait(false);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (AuthenticationException)
            {
                update(new MonitorUpdate(MonitorState.Unavailable, Issue: MonitorIssue.CertificateRejected));
                return;
            }
            catch (InvalidAccessCodeException)
            {
                update(new MonitorUpdate(MonitorState.Unavailable, Issue: MonitorIssue.AccessDenied));
                return;
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException
                                       || ex.GetType().Namespace?.StartsWith("MQTTnet", StringComparison.Ordinal) == true)
            {
                if (ex.InnerException is AuthenticationException)
                {
                    update(new MonitorUpdate(MonitorState.Unavailable, Issue: MonitorIssue.CertificateRejected));
                    return;
                }
            }

            int retrySeconds = Math.Min(30, 5 * Interlocked.Increment(ref failures));
            update(new MonitorUpdate(MonitorState.Reconnecting, RetrySeconds: retrySeconds));
            try { await Task.Delay(TimeSpan.FromSeconds(retrySeconds), stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }

    private async Task SubscribeAsync(MqttClientFactory factory, Action<MonitorUpdate> update,
        Action<PrinterSnapshot> report, CancellationToken stop)
    {
        using var client = factory.CreateMqttClient();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var document = new PrinterReport();
        PrinterCommands? controls = settings.AllowControl ? new(async (payload, cancellationToken) =>
        {
            var message = new MqttApplicationMessageBuilder()
                .WithTopic($"device/{settings.Serial}/request")
                .WithPayload(payload)
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtMostOnce)
                .Build();
            return (await client.PublishAsync(message, cancellationToken).ConfigureAwait(false)).IsSuccess;
        }) : null;
        client.DisconnectedAsync += _ =>
        {
            controls?.Disconnect();
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += message =>
        {
            var packet = message.ApplicationMessage;
            if (packet.Topic == topic && packet.Payload.Length is > 0 and <= MaximumReportSize
                && !(settings.AllowControl && packet.Retain))
            {
                var span = packet.Payload.IsSingleSegment ? packet.Payload.FirstSpan : packet.Payload.ToArray().AsSpan();
                if (document.Apply(span, DateTimeOffset.Now) is { } snapshot)
                {
                    controls?.Observe(snapshot);
                    report(snapshot);
                }
                else
                    controls?.ObserveReply(span);
            }
            return Task.CompletedTask;
        };

        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(settings.Address.ToString(), MqttPort, AddressFamily.InterNetwork)
            .WithStreamProvider(new PrinterMqttTransport(settings))
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithClientId("p2smon-" + Guid.NewGuid().ToString("N")[..15])
            .WithCredentials("bblp", settings.AccessCode)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(8))
            .Build();

        try
        {
            var connected = await client.ConnectAsync(options, stop).ConfigureAwait(false);
            if (connected.ResultCode is MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized)
                throw new InvalidAccessCodeException();
            if (connected.ResultCode != MqttClientConnectResultCode.Success)
                throw new IOException("MQTT connection refused.");

            var subscription = factory.CreateSubscribeOptionsBuilder().WithTopicFilter(topic).Build();
            var result = await client.SubscribeAsync(subscription, stop).ConfigureAwait(false);
            if (!result.Items.Any(item => item.ResultCode == MqttClientSubscribeResultCode.GrantedQoS0))
                throw new InvalidAccessCodeException();

            commands = controls;
            update(new MonitorUpdate(MonitorState.Listening));
            await disconnected.Task.WaitAsync(stop).ConfigureAwait(false);
        }
        finally
        {
            commands = null;
            controls?.Disconnect();
            if (client.IsConnected)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await client.DisconnectAsync(factory.CreateClientDisconnectOptionsBuilder().Build(), deadline.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException
                                           || ex.GetType().Namespace?.StartsWith("MQTTnet", StringComparison.Ordinal) == true) { }
            }
        }
    }

    private sealed class InvalidAccessCodeException : Exception;

    private sealed class PrinterMqttTransport(PrinterSettings settings) : IMqttClientStreamProvider
    {
        public async Task<Stream> ConnectAsync(EndPoint endpoint, CancellationToken cancellationToken)
        {
            // MQTTnet gets a stream only after both certificate-chain and printer-serial validation.
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            SslStream? secure = null;
            try
            {
                await socket.ConnectAsync(new IPEndPoint(settings.Address, MqttPort), cancellationToken).ConfigureAwait(false);
                secure = new SslStream(new NetworkStream(socket, ownsSocket: true));
                await secure.AuthenticateAsClientAsync(PrinterTls.Options(settings.Serial), cancellationToken).ConfigureAwait(false);
                return secure;
            }
            catch
            {
                secure?.Dispose();
                socket.Dispose();
                throw;
            }
        }
    }
}
