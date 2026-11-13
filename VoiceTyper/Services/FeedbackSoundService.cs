using System.Collections.Concurrent;
using System.IO;
using System.Media;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace VoiceTyper.Services;

/// <summary>Prepares and plays cues away from the keyboard and recording threads.</summary>
public sealed class FeedbackSoundService : IDisposable, IMMNotificationClient
{
    private enum Cue { Warmup, Recording, Transform }

    private readonly BlockingCollection<Cue> _requests = new();
    private readonly Thread _worker;
    private readonly string _soundsDirectory;
    private int _deviceChanged;
    private int _disposed;

    public FeedbackSoundService(string soundsDirectory)
    {
        _soundsDirectory = soundsDirectory;
        _worker = new Thread(Run) { IsBackground = true, Name = "VoiceTyper.FeedbackSounds" };
        _requests.Add(Cue.Warmup);
        _worker.Start();
    }

    public void PlayRecording() => Enqueue(Cue.Recording);
    public void PlayTransform() => Enqueue(Cue.Transform);

    private void Enqueue(Cue cue)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try { _requests.Add(cue); }
        catch (InvalidOperationException) { /* Shutdown raced with an audio notification. */ }
    }

    private void Run()
    {
        var sounds = new Dictionary<Cue, CachedSound>();
        CachedSound? active = null;
        MMDeviceEnumerator? devices = null;
        try
        {
            try
            {
                devices = new MMDeviceEnumerator();
                devices.RegisterEndpointNotificationCallback(this);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FeedbackSounds] Device notifications unavailable: {ex.Message}");
            }

            foreach (var request in _requests.GetConsumingEnumerable())
            {
                // Keep only the newest cue if hardware initialization was slow.
                var cue = request;
                while (_requests.TryTake(out var newer))
                {
                    if (newer != Cue.Warmup)
                        cue = newer;
                }
                if (Volatile.Read(ref _disposed) != 0)
                    break;

                try
                {
                    if (Interlocked.Exchange(ref _deviceChanged, 0) != 0)
                    {
                        foreach (var sound in sounds.Values)
                            sound.CloseOutput();
                        active = null;
                    }

                    if (cue == Cue.Warmup)
                    {
                        Prepare(Cue.Recording, "ping.mp3");
                        Prepare(Cue.Transform, "transform.mp3");
                        continue;
                    }

                    active?.Stop();
                    var selected = Prepare(cue, cue == Cue.Recording ? "ping.mp3" : "transform.mp3");
                    if (selected is null)
                    {
                        SystemSounds.Beep.Play();
                        continue;
                    }

                    selected.Play();
                    active = selected;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FeedbackSounds] Playback failed: {ex.Message}");
                    // Retry initialization on a later request; a disconnected endpoint
                    // must not permanently disable custom sounds.
                    Interlocked.Exchange(ref _deviceChanged, 1);
                    if (cue != Cue.Warmup)
                        SystemSounds.Beep.Play();
                }
            }

            CachedSound? Prepare(Cue cue, string file)
            {
                if (!sounds.TryGetValue(cue, out var sound))
                {
                    var path = Path.Combine(_soundsDirectory, file);
                    if (!File.Exists(path))
                        return null;
                    sound = new CachedSound(path);
                    sounds.Add(cue, sound);
                }
                sound.PrepareOutput();
                return sound;
            }
        }
        finally
        {
            if (devices is not null)
            {
                try { devices.UnregisterEndpointNotificationCallback(this); }
                catch (Exception ex) { Console.WriteLine($"[FeedbackSounds] Unregister failed: {ex.Message}"); }
                devices.Dispose();
            }
            foreach (var sound in sounds.Values)
            {
                try { sound.Dispose(); }
                catch (Exception ex) { Console.WriteLine($"[FeedbackSounds] Cleanup failed: {ex.Message}"); }
            }
            _requests.Dispose();
        }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow != DataFlow.Render || role != Role.Multimedia)
            return;
        Interlocked.Exchange(ref _deviceChanged, 1);
        Enqueue(Cue.Warmup);
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string deviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _requests.CompleteAdding();
        // Driver shutdown may be slow; never hold the UI waiting for it.
        _worker.Join(TimeSpan.FromMilliseconds(250));
    }

    private sealed class CachedSound : IDisposable
    {
        private readonly RawSourceWaveStream _audio;
        private readonly ManualResetEventSlim _stopped = new(true);
        private WaveOutEvent? _output;
        private int _failed;

        public CachedSound(string path)
        {
            // Decode once, so subsequent cues need neither file access nor MP3 setup.
            using var reader = new AudioFileReader(path);
            var pcm = new MemoryStream();
            reader.CopyTo(pcm);
            pcm.Position = 0;
            _audio = new RawSourceWaveStream(pcm, reader.WaveFormat);
        }

        public void PrepareOutput()
        {
            if (Interlocked.Exchange(ref _failed, 0) != 0)
                CloseOutput();
            if (_output is not null)
                return;

            var output = new WaveOutEvent { DesiredLatency = 60 };
            try { output.Init(_audio); }
            catch { output.Dispose(); throw; }
            output.PlaybackStopped += (_, e) =>
            {
                if (e.Exception is not null)
                    Interlocked.Exchange(ref _failed, 1);
                _stopped.Set();
            };
            _output = output;
        }

        public void Play()
        {
            Stop();
            _audio.Position = 0;
            _stopped.Reset();
            try { _output!.Play(); }
            catch { _stopped.Set(); throw; }
        }

        public void Stop()
        {
            if (_output is null)
                return;
            _output.Stop();
            // PlaybackState becomes Stopped before the playback worker exits.
            // Wait for its event before rewinding or releasing its buffers.
            if (!_stopped.Wait(TimeSpan.FromSeconds(2)))
                throw new TimeoutException("Sound playback did not stop.");
        }

        public void CloseOutput()
        {
            Stop();
            _output?.Dispose();
            _output = null;
        }

        public void Dispose()
        {
            CloseOutput();
            _audio.Dispose();
            _stopped.Dispose();
        }
    }
}
