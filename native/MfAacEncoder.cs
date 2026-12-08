using System;
using System.Runtime.InteropServices;

namespace Sound2Max
{
    /// <summary>
    /// Zero-dependency wrapper around Windows 10/11 built-in Media Foundation AAC-LC Encoder MFT
    /// (CLSID_AACMFTEncoder). Encodes 1024 stereo 16-bit LE PCM samples @ 48kHz into raw_data_block().
    /// </summary>
    internal sealed class MfAacEncoder : IDisposable
    {
        private static readonly Guid CLSID_AACMFTEncoder = new Guid("93AF0C51-2275-45d2-A35B-F2BA21CAED00");
        private static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_PCM = new Guid("00000001-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_AAC = new Guid("00001610-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new Guid("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new Guid("322de230-9eeb-43bd-ab7a-ff412251541d");
        private static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new Guid("bfbabe79-7434-4d1c-94f0-72a3b9e17188");

        [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
        [DllImport("mfplat.dll")] private static extern int MFShutdown();
        [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IMFMediaType ppMFType);
        [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IMFSample ppIMFSample);
        [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

        [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaType
        {
            int A1(); int A2(); int A3(); int A4(); int A5(); int A6(); int A7(); int A8(); int A9(); int A10();
            int A11(); int A12(); int A13(); int A14(); int A15(); int A16(); int A17(); int A18();
            [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        }

        [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
            [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
        }

        [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSample
        {
            int A1(); int A2(); int A3(); int A4(); int A5(); int A6(); int A7(); int A8(); int A9(); int A10();
            int A11(); int A12(); int A13(); int A14(); int A15(); int A16(); int A17(); int A18(); int A19(); int A20();
            int A21(); int A22(); int A23(); int A24(); int A25(); int A26(); int A27(); int A28(); int A29(); int A30();
            [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
            [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
            [PreserveSig] int GetSampleTime(out long phnsSampleTime);
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
            [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
            [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_STREAM_INFO
        {
            public uint dwFlags;
            public uint cbSize;
            public uint cbAlignment;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_DATA_BUFFER
        {
            public uint dwStreamID;
            public IntPtr pSample;
            public uint dwStatus;
            public IntPtr pEvents;
        }

        [ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFTransform
        {
            [PreserveSig] int GetStreamLimits(out uint a, out uint b, out uint c, out uint d);
            [PreserveSig] int GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
            [PreserveSig] int GetStreamIDs(uint a, IntPtr b, uint c, IntPtr d);
            [PreserveSig] int GetInputStreamInfo(uint dwInputStreamID, IntPtr pStreamInfo);
            [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
            [PreserveSig] int GetAttributes(out IntPtr ppAttributes);
            [PreserveSig] int GetInputStreamAttributes(uint id, out IntPtr pp);
            [PreserveSig] int GetOutputStreamAttributes(uint id, out IntPtr pp);
            [PreserveSig] int DeleteInputStream(uint id);
            [PreserveSig] int AddInputStreams(uint c, IntPtr ids);
            [PreserveSig] int GetInputAvailableType(uint id, uint idx, out IMFMediaType ppType);
            [PreserveSig] int GetOutputAvailableType(uint id, uint idx, out IMFMediaType ppType);
            [PreserveSig] int SetInputType(uint id, IMFMediaType pType, uint dwFlags);
            [PreserveSig] int SetOutputType(uint id, IMFMediaType pType, uint dwFlags);
            [PreserveSig] int GetInputCurrentType(uint id, out IMFMediaType ppType);
            [PreserveSig] int GetOutputCurrentType(uint id, out IMFMediaType ppType);
            [PreserveSig] int GetInputStatus(uint id, out uint pdwFlags);
            [PreserveSig] int GetOutputStatus(out uint pdwFlags);
            [PreserveSig] int SetOutputBounds(long hnsLower, long hnsUpper);
            [PreserveSig] int ProcessEvent(uint id, IntPtr pEvent);
            [PreserveSig] int ProcessMessage(uint eMessage, IntPtr ulParam);
            [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
            [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, ref MFT_OUTPUT_DATA_BUFFER pOutputSamples, out uint pdwStatus);
        }

        private readonly object _lock = new object();
        private readonly int _sampleRate;
        private readonly long _frameDurationHns;
        private IMFTransform _mft;
        private uint _outBufSize;
        private long _ptsHns;
        private bool _mfStarted;
        private bool _disposed;

        public MfAacEncoder(int sampleRate, int bitrateKbps)
        {
            _sampleRate = sampleRate;
            _frameDurationHns = (long)Math.Round(1024.0 * 10000000.0 / sampleRate);

            int hr = MFStartup(0x00020070, 0);
            if (hr != 0) throw new COMException("MFStartup failed", hr);
            _mfStarted = true;

            try
            {
                Type t = Type.GetTypeFromCLSID(CLSID_AACMFTEncoder);
                _mft = (IMFTransform)Activator.CreateInstance(t);

                // Clamp bitrate to values supported by Windows Media Foundation AAC MFT
                uint avgBytesPerSec = (uint)(Math.Max(96, Math.Min(320, bitrateKbps)) * 1000 / 8);

                IMFMediaType outT;
                MFCreateMediaType(out outT);
                try
                {
                    Guid kMaj = MF_MT_MAJOR_TYPE, vMaj = MFMediaType_Audio;
                    Guid kSub = MF_MT_SUBTYPE, vSub = MFAudioFormat_AAC;
                    Guid kBits = MF_MT_AUDIO_BITS_PER_SAMPLE, kSr = MF_MT_AUDIO_SAMPLES_PER_SECOND;
                    Guid kCh = MF_MT_AUDIO_NUM_CHANNELS, kBps = MF_MT_AUDIO_AVG_BYTES_PER_SECOND;
                    Guid kPt = MF_MT_AAC_PAYLOAD_TYPE;

                    outT.SetGUID(ref kMaj, ref vMaj);
                    outT.SetGUID(ref kSub, ref vSub);
                    outT.SetUINT32(ref kBits, 16);
                    outT.SetUINT32(ref kSr, (uint)sampleRate);
                    outT.SetUINT32(ref kCh, 2);
                    outT.SetUINT32(ref kBps, avgBytesPerSec);
                    outT.SetUINT32(ref kPt, 0); // raw_data_block (no ADTS header)

                    hr = _mft.SetOutputType(0, outT, 0);
                    if (hr != 0)
                    {
                        // Fallback to 192 kbps on older Windows 10 builds where 256/320 may be unavailable
                        outT.SetUINT32(ref kBps, 24000);
                        hr = _mft.SetOutputType(0, outT, 0);
                        if (hr != 0) throw new COMException("MF AAC SetOutputType failed", hr);
                    }
                }
                finally { Marshal.ReleaseComObject(outT); }

                IMFMediaType inT;
                MFCreateMediaType(out inT);
                try
                {
                    Guid kMaj = MF_MT_MAJOR_TYPE, vMaj = MFMediaType_Audio;
                    Guid kSub = MF_MT_SUBTYPE, vSub = MFAudioFormat_PCM;
                    Guid kBits = MF_MT_AUDIO_BITS_PER_SAMPLE, kSr = MF_MT_AUDIO_SAMPLES_PER_SECOND;
                    Guid kCh = MF_MT_AUDIO_NUM_CHANNELS, kBps = MF_MT_AUDIO_AVG_BYTES_PER_SECOND;
                    Guid kBa = MF_MT_AUDIO_BLOCK_ALIGNMENT;

                    inT.SetGUID(ref kMaj, ref vMaj);
                    inT.SetGUID(ref kSub, ref vSub);
                    inT.SetUINT32(ref kBits, 16);
                    inT.SetUINT32(ref kSr, (uint)sampleRate);
                    inT.SetUINT32(ref kCh, 2);
                    inT.SetUINT32(ref kBps, (uint)(sampleRate * 4));
                    inT.SetUINT32(ref kBa, 4);

                    hr = _mft.SetInputType(0, inT, 0);
                    if (hr != 0) throw new COMException("MF AAC SetInputType failed", hr);
                }
                finally { Marshal.ReleaseComObject(inT); }

                MFT_OUTPUT_STREAM_INFO osi;
                _mft.GetOutputStreamInfo(0, out osi);
                _outBufSize = Math.Max(osi.cbSize, 4096U);
                _mft.ProcessMessage(0x10000000, IntPtr.Zero); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING

                // Prime MDCT encoder window with 2 silent frames so real audio outputs immediately on frame 0
                byte[] silence = new byte[1024 * 4];
                Encode(silence);
                Encode(silence);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>Encode 1024 stereo s16le samples (4096 bytes) into one raw AAC-LC frame.</summary>
        public byte[] Encode(byte[] pcmS16Le)
        {
            if (pcmS16Le == null || pcmS16Le.Length != 4096)
                throw new ArgumentException("AAC-LC frame requires 4096 bytes (1024 stereo s16le samples)");

            lock (_lock)
            {
                if (_disposed || _mft == null) return null;

                IMFSample inS = null;
                IMFMediaBuffer inB = null;
                try
                {
                    MFCreateSample(out inS);
                    MFCreateMemoryBuffer(4096, out inB);
                    IntPtr pBuf; uint maxL, curL;
                    inB.Lock(out pBuf, out maxL, out curL);
                    Marshal.Copy(pcmS16Le, 0, pBuf, 4096);
                    inB.Unlock();
                    inB.SetCurrentLength(4096);
                    inS.AddBuffer(inB);
                    inS.SetSampleTime(_ptsHns);
                    inS.SetSampleDuration(_frameDurationHns);
                    _ptsHns += _frameDurationHns;
                    int hrIn = _mft.ProcessInput(0, inS, 0);
                    if (hrIn != 0) return null;
                }
                finally
                {
                    if (inB != null) Marshal.ReleaseComObject(inB);
                    if (inS != null) Marshal.ReleaseComObject(inS);
                }

                IMFSample outS = null;
                IMFMediaBuffer outB = null;
                IntPtr outSPtr = IntPtr.Zero;
                try
                {
                    MFCreateSample(out outS);
                    MFCreateMemoryBuffer(_outBufSize, out outB);
                    outS.AddBuffer(outB);
                    outSPtr = Marshal.GetComInterfaceForObject(outS, typeof(IMFSample));
                    var odb = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = outSPtr };
                    uint status;
                    int hrOut = _mft.ProcessOutput(0, 1, ref odb, out status);
                    if (hrOut != 0) return null;

                    uint outLen;
                    outB.GetCurrentLength(out outLen);
                    if (outLen == 0) return null;

                    byte[] rawAac = new byte[outLen];
                    IntPtr obPtr; uint om, oc;
                    outB.Lock(out obPtr, out om, out oc);
                    Marshal.Copy(obPtr, rawAac, 0, (int)outLen);
                    outB.Unlock();
                    return rawAac;
                }
                finally
                {
                    if (outSPtr != IntPtr.Zero) Marshal.Release(outSPtr);
                    if (outB != null) Marshal.ReleaseComObject(outB);
                    if (outS != null) Marshal.ReleaseComObject(outS);
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_mft != null)
                {
                    try { _mft.ProcessMessage(0x10000001, IntPtr.Zero); } catch { }
                    try { Marshal.ReleaseComObject(_mft); } catch { }
                    _mft = null;
                }
                if (_mfStarted)
                {
                    _mfStarted = false;
                    try { MFShutdown(); } catch { }
                }
            }
        }
    }
}
