namespace P2SMonitor.Camera;

internal sealed class LatestCameraFrame(int frameSize)
{
    private readonly object gate = new();
    private byte[] pending = new byte[frameSize];
    private byte[] displayed = new byte[frameSize];
    private bool renderQueued;

    public bool Offer(byte[] pixels)
    {
        lock (gate)
        {
            pixels.AsSpan().CopyTo(pending);
            if (renderQueued) return false;
            renderQueued = true;
            return true;
        }
    }

    public byte[] Take()
    {
        lock (gate)
        {
            // The UI can use the returned buffer until it asks for the next frame.
            (pending, displayed) = (displayed, pending);
            renderQueued = false;
            return displayed;
        }
    }
}
