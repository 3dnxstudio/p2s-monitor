using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;
using BambuBar.Core.Camera;
using P2SMonitor.Connection;

namespace P2SMonitor.Camera;

internal enum CameraIssue
{
    Unavailable, LiveviewUnavailable, CertificateRejected, Unauthorized, Unreachable, TimedOut, Closed,
    Unsupported, Malformed, DecoderMissing, DecoderTooSlow, DecoderStartFailed, DecoderInterrupted,
    DecodeFailed, DecoderNoFrames
}

internal sealed class LiveCamera(PrinterSettings settings)
{
    public const int Width = 960;
    public const int Height = 540;
    public const int Stride = Width * 4;
    private const int MaximumFrameRate = 30;

    public async Task WatchAsync(Func<byte[], CancellationToken, Task> display, CancellationToken stop)
    {
        string? executable = FindDecoder();
        if (executable is null)
            throw new CameraDisplayException(CameraIssue.DecoderMissing);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var frames = Channel.CreateBounded<VideoFrame>(new BoundedChannelOptions(90)
        {
            SingleReader = true,
            SingleWriter = true
        });
        var failure = new TaskCompletionSource<CameraIssue>(TaskCreationOptions.RunContinuationsAsynchronously);
        var camera = CameraClient.Create(new CameraConfig
        {
            Host = settings.Address.ToString(),
            Serial = settings.Serial,
            AccessCode = settings.AccessCode
        });
        camera.OnEvent = notice =>
        {
            if (notice is CameraEvent.Failed stopped)
                failure.TrySetResult(stopped.Failure switch
                {
                    CameraFailure.LiveviewUnavailable => CameraIssue.LiveviewUnavailable,
                    CameraFailure.CertificateRejected => CameraIssue.CertificateRejected,
                    CameraFailure.Unauthorized => CameraIssue.Unauthorized,
                    CameraFailure.Unreachable => CameraIssue.Unreachable,
                    CameraFailure.TimedOut => CameraIssue.TimedOut,
                    CameraFailure.Closed => CameraIssue.Closed,
                    CameraFailure.Unsupported => CameraIssue.Unsupported,
                    CameraFailure.Malformed => CameraIssue.Malformed,
                    _ => CameraIssue.Unavailable
                });
            else if (notice is CameraEvent.Video picture && !frames.Writer.TryWrite(picture.Frame))
                failure.TrySetResult(CameraIssue.DecoderTooSlow);
        };

        camera.Start();
        var decoder = DecodeAsync(executable, frames.Reader, display, lifetime.Token);
        try
        {
            if (await Task.WhenAny(decoder, failure.Task).ConfigureAwait(false) == failure.Task)
                throw new CameraDisplayException(await failure.Task.ConfigureAwait(false));
            await decoder.ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            camera.Stop();
            frames.Writer.TryComplete();
            try { await decoder.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or CameraDisplayException) { }
            await camera.Completion.ConfigureAwait(false);
        }
    }

    private static string? FindDecoder()
    {
        string? configured = Environment.GetEnvironmentVariable("P2S_MONITOR_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured) && File.Exists(configured))
            return configured;

        string alongside = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(alongside)) return alongside;

        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            string executable = Path.Combine(directory, "ffmpeg.exe");
            if (File.Exists(executable)) return executable;
        }

        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "BambuStudio", "cameratools", "ffmpeg.exe");
        return File.Exists(installed) ? installed : null;
    }

    internal static async Task DecodeAsync(string executable, ChannelReader<VideoFrame> source,
        Func<byte[], CancellationToken, Task> display, CancellationToken stop)
    {
        var first = await source.ReadAsync(stop).ConfigureAwait(false);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
            "-probesize", "32", "-analyzeduration", "0", "-f",
            first.Format.Codec == VideoCodec.H264 ? "h264" : "hevc",
            "-i", "pipe:0", "-an", "-filter_threads", "1",
            "-vf", $"fps='min(source_fps,{MaximumFrameRate})',scale={Width}:{Height}:force_original_aspect_ratio=decrease,pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2",
            "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"
        })
            info.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) throw new CameraDisplayException(CameraIssue.DecoderStartFailed);
        }
        catch (Win32Exception)
        {
            throw new CameraDisplayException(CameraIssue.DecoderStartFailed);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, lifetime.Token);
        var input = SendFramesAsync(process.StandardInput.BaseStream, source, first, lifetime.Token);
        var output = DisplayFramesAsync(process.StandardOutput.BaseStream, display, lifetime.Token);
        try
        {
            var finished = await Task.WhenAny(input, output).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
            if (finished == input)
                await output.ConfigureAwait(false);
        }
        catch (EndOfStreamException) when (!stop.IsCancellationRequested)
        {
            if (!input.IsCompletedSuccessfully)
                throw new CameraDisplayException(CameraIssue.DecoderInterrupted);
        }
        catch (IOException) when (!stop.IsCancellationRequested)
        {
            throw new CameraDisplayException(CameraIssue.DecodeFailed);
        }
        finally
        {
            lifetime.Cancel();
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            try { await Task.WhenAll(input, output, errors).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or CameraDisplayException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    private static async Task SendFramesAsync(Stream output, ChannelReader<VideoFrame> source,
        VideoFrame first, CancellationToken stop)
    {
        await using (output.ConfigureAwait(false))
        {
            await WriteFrameAsync(output, first, stop).ConfigureAwait(false);
            await foreach (var frame in source.ReadAllAsync(stop).ConfigureAwait(false))
                await WriteFrameAsync(output, frame, stop).ConfigureAwait(false);
        }
    }

    private static async Task WriteFrameAsync(Stream output, VideoFrame frame, CancellationToken stop)
    {
        if (frame.IsKeyframe)
            await output.WriteAsync(frame.Format.AnnexBParameterSets, stop).ConfigureAwait(false);
        await output.WriteAsync(frame.Data, stop).ConfigureAwait(false);
    }

    private static async Task DisplayFramesAsync(Stream input, Func<byte[], CancellationToken, Task> display,
        CancellationToken stop)
    {
        var buffer = new byte[Stride * Height];
        while (!stop.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await input.ReadExactlyAsync(buffer, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                throw new CameraDisplayException(CameraIssue.DecoderNoFrames);
            }
            await display(buffer, stop).ConfigureAwait(false);
        }
    }
}

internal sealed class CameraDisplayException(CameraIssue issue) : Exception(issue.ToString())
{
    public CameraIssue Issue { get; } = issue;
}
