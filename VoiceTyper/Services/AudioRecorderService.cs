using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace VoiceTyper.Services;

/// <summary>Prepares a stopped WASAPI stream; captures audio only during a recording.</summary>
public sealed class AudioRecorderService : IDisposable, IMMNotificationClient
{
    private const int SampleRate = 24000;
    private const int BytesPerSecond = SampleRate * 2;
    private readonly object _requestSync = new();
    private readonly ConcurrentQueue<Action> _requests = new();
    private readonly AutoResetEvent _commandReady = new(false);
    private readonly AutoResetEvent _audioReady = new(false);
    private readonly Thread _worker;
    private bool _disposed;

    // Only the audio worker accesses the following state and COM interfaces.
    private MMDeviceEnumerator? _devices;
    private MMDevice? _device;
    private AudioClient? _client;
    private AudioCaptureClient? _capture;
    private bool _notificationsRegistered;
    private bool _shutdown;
    private bool _enabled;
    private bool _isRecording;
    private int _deviceNumber;
    private string? _preferredEndpointId;
    private long _recordedBytes;
    private Exception? _captureError;
    private int _refreshQueued;

    public AudioRecorderService()
    {
        _worker = new Thread(Run)
        {
            IsBackground = true,
            Name = "VoiceTyper.Microphone",
            Priority = ThreadPriority.AboveNormal
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public int DeviceNumber
    {
        get => Invoke(() => _deviceNumber);
        set => Invoke(() =>
        {
            _deviceNumber = value;
            _preferredEndpointId = null;
            CloseStream();
            if (_enabled)
                PrepareStream();
            return true;
        });
    }

    public event Action<byte[]>? AudioChunkAvailable;
    public double LastRecordingDurationSeconds { get; private set; }
    internal MicrophoneSpectrum Spectrum { get; } = new(SampleRate);

    public static List<string> GetMicrophoneDevices()
    {
        var devices = new List<string>();
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
            devices.Add(WaveInEvent.GetCapabilities(i).ProductName);
        return devices;
    }

    public void Warmup() => SetCaptureEnabled(true);

    public void SetCaptureEnabled(bool enabled) => Invoke(() =>
    {
        _enabled = enabled;
        if (enabled)
            PrepareStream();
        else
            CloseStream();
        return true;
    });

    public void StartRecording() => Invoke(() =>
    {
        if (!_enabled)
            throw new InvalidOperationException("Dictation is disabled.");
        if (_isRecording)
            return true;
        if (_client is null)
            PrepareStream();
        _captureError = null;
        _recordedBytes = 0;
        Spectrum.Reset();
        _client!.Start();
        _isRecording = true;
        return true;
    });

    public bool StopRecording() => Invoke(() =>
    {
        if (_isRecording)
        {
            try
            {
                _client!.Stop();
                // Collect the final packet before the caller commits transcription.
                ReadPackets();
                _isRecording = false;
                Spectrum.Reset();
                _client.Reset();
            }
            catch
            {
                CloseStream();
                throw;
            }
        }
        LastRecordingDurationSeconds = _recordedBytes / (double)BytesPerSecond;
        var hasAudio = _recordedBytes >= 4800;
        _recordedBytes = 0;
        if (_captureError is not null)
            throw new InvalidOperationException("Microphone capture was interrupted.", _captureError);
        return hasAudio;
    });

    private T Invoke<T>(Func<T> action)
    {
        if (Environment.CurrentManagedThreadId == _worker.ManagedThreadId)
            return action();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_requestSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _requests.Enqueue(() =>
            {
                try { completion.SetResult(action()); }
                catch (Exception ex) { completion.SetException(ex); }
            });
            _commandReady.Set();
        }
        return completion.Task.GetAwaiter().GetResult();
    }

    private void Run()
    {
        try
        {
            var events = new WaitHandle[] { _commandReady, _audioReady };
            while (!_shutdown)
            {
                var signaled = WaitHandle.WaitAny(events);
                while (_requests.TryDequeue(out var action))
                    action();
                if (signaled == 1 && _isRecording)
                {
                    try { ReadPackets(); }
                    catch (Exception ex)
                    {
                        _captureError = ex;
                        Console.WriteLine($"[AudioRecorder] Capture interrupted: {ex.Message}");
                        CloseStream();
                    }
                }
            }
        }
        finally
        {
            CloseStream();
            if (_devices is not null)
            {
                if (_notificationsRegistered)
                {
                    try { _devices.UnregisterEndpointNotificationCallback(this); }
                    catch (Exception ex) { Console.WriteLine($"[AudioRecorder] Unregister failed: {ex.Message}"); }
                }
                _devices.Dispose();
            }
            _commandReady.Dispose();
            _audioReady.Dispose();
        }
    }

    private void PrepareStream()
    {
        _devices ??= new MMDeviceEnumerator();
        if (!_notificationsRegistered)
        {
            _devices.RegisterEndpointNotificationCallback(this);
            _notificationsRegistered = true;
        }

        var endpointId = ResolveEndpointId();
        if (_client is not null && _device?.ID == endpointId)
            return;
        CloseStream();
        try
        {
            _device = _devices.GetDevice(endpointId);
            _client = _device.AudioClient;
            _audioReady.Reset();
            _client.Initialize(AudioClientShareMode.Shared,
                AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm |
                AudioClientStreamFlags.SrcDefaultQuality,
                100_000, 0, new WaveFormat(SampleRate, 16, 1), Guid.Empty);
            _client.SetEventHandle(_audioReady.SafeWaitHandle.DangerousGetHandle());
            _capture = _client.AudioCaptureClient;
            // Deliberately do not call Start or read packets during preparation.
            // Windows keeps this audio session inactive until the hotkey starts it.
        }
        catch
        {
            CloseStream();
            throw;
        }
    }

    private string ResolveEndpointId()
    {
        if (_preferredEndpointId is not null)
        {
            try
            {
                using var preferred = _devices!.GetDevice(_preferredEndpointId);
                if (preferred.State == DeviceState.Active)
                    return _preferredEndpointId;
            }
            catch (COMException) { /* The selected USB microphone may have disconnected. */ }
        }
        var count = WaveInEvent.DeviceCount;
        if (count == 0)
            throw new InvalidOperationException("No microphone is connected.");
        var index = Math.Clamp(_deviceNumber, 0, count - 1);
        var sizePointer = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            Marshal.WriteIntPtr(sizePointer, IntPtr.Zero);
            MmException.Try(WaveInMessage((IntPtr)index, 0x0812, sizePointer, IntPtr.Zero), "Get microphone endpoint size");
            var size = checked((int)Marshal.ReadIntPtr(sizePointer).ToInt64());
            if (size <= 0 || size > 65536)
                throw new InvalidOperationException("Invalid microphone endpoint identifier.");
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                MmException.Try(WaveInMessage((IntPtr)index, 0x0811, buffer, (IntPtr)size), "Get microphone endpoint");
                var id = Marshal.PtrToStringUni(buffer) ?? throw new InvalidOperationException("Missing microphone endpoint.");
                _preferredEndpointId ??= id;
                return id;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { Marshal.FreeHGlobal(sizePointer); }
    }

    private void ReadPackets()
    {
        while (_capture!.GetNextPacketSize() > 0)
        {
            var buffer = _capture.GetBuffer(out var frames, out var flags);
            byte[] chunk;
            try
            {
                chunk = new byte[frames * 2]; // 24 kHz mono PCM16.
                if ((flags & AudioClientBufferFlags.Silent) == 0)
                    Marshal.Copy(buffer, chunk, 0, chunk.Length);
            }
            finally { _capture.ReleaseBuffer(frames); }
            _recordedBytes += chunk.Length;
            Spectrum.AddSamples(MemoryMarshal.Cast<byte, short>(chunk.AsSpan()));
            AudioChunkAvailable?.Invoke(chunk);
        }
    }

    private void CloseStream()
    {
        _isRecording = false;
        Spectrum.Reset();
        if (_client is not null)
        {
            try { _client.Stop(); }
            catch (Exception ex) { Console.WriteLine($"[AudioRecorder] Stop failed: {ex.Message}"); }
            _client.Dispose();
            _client = null;
            _capture = null;
        }
        _device?.Dispose();
        _device = null;
    }

    private void QueueDeviceRefresh()
    {
        lock (_requestSync)
        {
            if (_disposed || Interlocked.Exchange(ref _refreshQueued, 1) != 0)
                return;
            _requests.Enqueue(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                if (!_enabled)
                    return;
                try { PrepareStream(); }
                catch (Exception ex) { Console.WriteLine($"[AudioRecorder] Device refresh failed: {ex.Message}"); }
            });
            _commandReady.Set();
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => QueueDeviceRefresh();
    public void OnDeviceAdded(string deviceId) => QueueDeviceRefresh();
    public void OnDeviceRemoved(string deviceId) => QueueDeviceRefresh();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Capture)
            QueueDeviceRefresh();
    }
    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }

    public void Dispose()
    {
        lock (_requestSync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _requests.Enqueue(() => _shutdown = true);
            _commandReady.Set();
        }
        if (Environment.CurrentManagedThreadId != _worker.ManagedThreadId)
            _worker.Join();
    }

    [DllImport("winmm.dll", EntryPoint = "waveInMessage")]
    private static extern MmResult WaveInMessage(IntPtr device, uint message, IntPtr parameter1, IntPtr parameter2);
}
