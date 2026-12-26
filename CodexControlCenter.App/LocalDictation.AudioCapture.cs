using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace CodexControlCenter.App;

internal sealed class DictationAudioCapture
{
    internal const int SampleRate = 16_000;
    private const int BytesPerSample = 2;
    private const int ChunkSize = 1600;
    private const int MaxRecordingBytes = SampleRate * BytesPerSample * 300;
    private const uint CallbackEvent = 0x00050000;
    private const uint HeaderDone = 1;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();

    private readonly AutoResetEvent _ready = new(false);
    private readonly ManualResetEvent _stop = new(false);
    private readonly object _gate = new();
    private readonly InputBuffer?[] _buffers = new InputBuffer[4];
    private readonly Action<int> _onLevel;
    private IntPtr _device;
    private bool _closed;

    public DictationAudioCapture(Action<int> onLevel)
    {
        _onLevel = onLevel;
        var format = new WaveFormat
        {
            Tag = 1, Channels = 1, SamplesPerSecond = SampleRate,
            BytesPerSecond = SampleRate * BytesPerSample, BlockAlign = BytesPerSample, BitsPerSample = 16
        };
        try
        {
            Check(waveInOpen(out _device, uint.MaxValue, ref format, _ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent));
            for (var index = 0; index < _buffers.Length; index++)
            {
                var buffer = new InputBuffer();
                _buffers[index] = buffer;
                Check(waveInPrepareHeader(_device, buffer.Header, HeaderSize));
                buffer.Prepared = true;
                Check(waveInAddBuffer(_device, buffer.Header, HeaderSize));
            }
            Check(waveInStart(_device));
            Completed = Task.Run(ReadRecording);
        }
        catch
        {
            CleanUp();
            throw;
        }
    }

    public Task<byte[]> Completed { get; }

    public void Stop()
    {
        lock (_gate)
            if (!_closed) _stop.Set();
    }

    private byte[] ReadRecording()
    {
        using var recording = new MemoryStream();
        var bytes = new byte[ChunkSize];
        var index = 0;
        var wait = new WaitHandle[] { _stop, _ready };
        try
        {
            while (recording.Length < MaxRecordingBytes && WaitHandle.WaitAny(wait) == 1)
                while (TakeBuffer(recycle: true) && recording.Length < MaxRecordingBytes) { }
            Check(waveInStop(_device));
            Check(waveInReset(_device));
            for (var remaining = 0; remaining < _buffers.Length && TakeBuffer(recycle: false); remaining++) { }
            return recording.ToArray();
        }
        finally { CleanUp(); }

        bool TakeBuffer(bool recycle)
        {
            var buffer = _buffers[index]!;
            var header = Marshal.PtrToStructure<WaveHeader>(buffer.Header);
            if ((header.Flags & HeaderDone) == 0) return false;
            var count = (int)Math.Min(header.BytesRecorded, (uint)bytes.Length);
            count = (int)Math.Min(count, MaxRecordingBytes - recording.Length);
            if (count > 0)
            {
                Marshal.Copy(buffer.Data, bytes, 0, count);
                recording.Write(bytes, 0, count);
                if (recycle) _onLevel(Level(bytes.AsSpan(0, count)));
            }
            if (recycle) Check(waveInAddBuffer(_device, buffer.Header, HeaderSize));
            index = (index + 1) % _buffers.Length;
            return true;
        }
    }

    private void CleanUp()
    {
        if (_device != IntPtr.Zero) waveInReset(_device);
        foreach (var buffer in _buffers)
        {
            if (buffer is null) continue;
            if (_device != IntPtr.Zero && buffer.Prepared) waveInUnprepareHeader(_device, buffer.Header, HeaderSize);
            Marshal.FreeHGlobal(buffer.Header);
            Marshal.FreeHGlobal(buffer.Data);
        }
        if (_device != IntPtr.Zero) waveInClose(_device);
        lock (_gate)
        {
            _closed = true;
            _ready.Dispose();
            _stop.Dispose();
        }
    }

    private static int Level(ReadOnlySpan<byte> bytes)
    {
        var samples = bytes.Length / BytesPerSample;
        if (samples == 0) return 0;
        double energy = 0;
        for (var offset = 0; offset < samples * BytesPerSample; offset += BytesPerSample)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(bytes[offset..]) / 32768d;
            energy += sample * sample;
        }
        return (int)Math.Clamp(100 * (10 * Math.Log10(energy / samples) + 55) / 55, 0, 100);
    }

    private static void Check(uint result)
    {
        if (result != 0)
            throw new InvalidOperationException($"Windows could not record from the default microphone (audio error {result}).");
    }

    private sealed class InputBuffer
    {
        public InputBuffer()
        {
            Data = Marshal.AllocHGlobal(ChunkSize);
            try
            {
                Header = Marshal.AllocHGlobal((int)HeaderSize);
                Marshal.StructureToPtr(new WaveHeader { Data = Data, BufferLength = ChunkSize }, Header, false);
            }
            catch
            {
                if (Header != IntPtr.Zero) Marshal.FreeHGlobal(Header);
                Marshal.FreeHGlobal(Data);
                throw;
            }
        }
        public IntPtr Data { get; }
        public IntPtr Header { get; }
        public bool Prepared { get; set; }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag;
        public ushort Channels;
        public uint SamplesPerSecond;
        public uint BytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public UIntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public UIntPtr Reserved;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInOpen(out IntPtr device, uint deviceId, ref WaveFormat format,
        IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInPrepareHeader(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInAddBuffer(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInStart(IntPtr device);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInStop(IntPtr device);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInReset(IntPtr device);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInUnprepareHeader(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInClose(IntPtr device);
}
