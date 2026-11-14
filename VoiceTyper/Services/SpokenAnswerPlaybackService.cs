using System.IO;
using NAudio.Wave;

namespace VoiceTyper.Services;

public sealed class SpokenAnswerPlaybackService
{
    public Task PlayAsync(byte[] pcm, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var audio = new RawSourceWaveStream(new MemoryStream(pcm, writable: false), new WaveFormat(24000, 16, 1));
        using var output = new WaveOutEvent { DesiredLatency = 80 };
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        var initialized = false;
        output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception is not null)
                stopped.TrySetException(e.Exception);
            else
                stopped.TrySetResult();
        };
        using var cancellation = cancellationToken.Register(() =>
        {
            lock (sync)
            {
                try { if (initialized) output.Stop(); }
                catch (Exception ex) { stopped.TrySetException(ex); }
                stopped.TrySetCanceled(cancellationToken);
            }
        });

        // Initialization may take time on battery. Cancellation must not wait on
        // that work, and a canceled request must never start playing afterward.
        output.Init(audio);
        lock (sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            initialized = true;
            output.Play();
        }
        await stopped.Task;
        cancellationToken.ThrowIfCancellationRequested();
    }, cancellationToken);
}
