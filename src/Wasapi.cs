using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MeetingAudio
{
    internal sealed class Endpoint
    {
        public string Id, Name;
        public bool IsDefault, IsCommunications;

        public override string ToString() { return Name; }
    }

    // Keep each stream on one thread, from activation through disposal.
    internal sealed class Wasapi : IDisposable
    {
        const int LoopbackFlag = 0x20000, Silent = 2, TimestampError = 4;
        const int Render = 0, Capture = 1, Active = 1;
        const int ConsoleRole = 0, MultimediaRole = 1, CommunicationsRole = 2;
        readonly string source;
        IAudioClient client;
        IAudioCaptureClient input;
        AudioFormat format;
        bool started;

        public static List<Endpoint> Devices(bool loopback)
        {
            int flow = loopback ? Render : Capture;
            var result = new List<Endpoint>();
            IMMDeviceEnumerator devices = null;
            IMMDeviceCollection list = null;
            try
            {
                devices = CreateEnumerator();
                string regular = DefaultId(devices, flow, MultimediaRole) ?? DefaultId(devices, flow, ConsoleRole);
                string calls = DefaultId(devices, flow, CommunicationsRole);
                Check(devices.EnumAudioEndpoints(flow, Active, out list), "Список аудиоустройств");
                int count;
                Check(list.GetCount(out count), "Список аудиоустройств");
                for (int i = 0; i < count; ++i)
                {
                    IMMDevice device = null;
                    try
                    {
                        // A device can disappear while the list is being populated.
                        string id;
                        if (list.Item(i, out device) < 0 || device.GetId(out id) < 0) continue;
                        result.Add(new Endpoint {
                            Id = id,
                            Name = FriendlyName(device) ?? id,
                            IsDefault = String.Equals(id, regular, StringComparison.OrdinalIgnoreCase),
                            IsCommunications = String.Equals(id, calls, StringComparison.OrdinalIgnoreCase)
                        });
                    }
                    finally { Release(device); }
                }
                return result;
            }
            finally { Release(list); Release(devices); }
        }

        static IMMDeviceEnumerator CreateEnumerator()
        {
            try { return (IMMDeviceEnumerator)new MMDeviceEnumerator(); }
            catch (COMException ex)
            {
                throw new InvalidOperationException("Не удалось получить аудиоустройства. Проверьте службу Windows Audio.", ex);
            }
        }

        static string DefaultId(IMMDeviceEnumerator devices, int flow, int role)
        {
            IMMDevice device = null;
            try
            {
                string id;
                if (devices.GetDefaultAudioEndpoint(flow, role, out device) < 0) return null;
                return device.GetId(out id) < 0 ? null : id;
            }
            finally { Release(device); }
        }

        static string FriendlyName(IMMDevice device)
        {
            IPropertyStore properties = null;
            var value = new PropVariant();
            try
            {
                if (device.OpenPropertyStore(0, out properties) < 0) return null;
                var key = new PropertyKey { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 };
                if (properties.GetValue(ref key, out value) < 0 || value.Type != (ushort)VarEnum.VT_LPWSTR)
                    return null;
                return Marshal.PtrToStringUni(value.Text);
            }
            finally { PropVariantClear(ref value); Release(properties); }
        }

        public Wasapi(string endpointId, bool loopback)
        {
            source = loopback ? "Звук компьютера" : "Микрофон";
            IMMDeviceEnumerator devices = null;
            IMMDevice device = null;
            IntPtr mix = IntPtr.Zero;
            try
            {
                devices = CreateEnumerator();
                Check(devices.GetDevice(endpointId, out device), source);
                Guid clientId = typeof(IAudioClient).GUID;
                Check(device.Activate(ref clientId, 23 /* CLSCTX_ALL */, IntPtr.Zero, out client), source);
                Check(client.GetMixFormat(out mix), source);
                format = new AudioFormat(mix, source);
                // Shared, timer-driven streams with 250 ms room for scheduling delays.
                Check(client.Initialize(0, loopback ? LoopbackFlag : 0, 2500000L, 0, mix, IntPtr.Zero), source);
                Guid captureId = typeof(IAudioCaptureClient).GUID;
                Check(client.GetService(ref captureId, out input), source);
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                Marshal.FreeCoTaskMem(mix);
                Release(device);
                Release(devices);
            }
        }

        public void Start()
        {
            Check(client.Start(), source);
            started = true;
        }

        public void Drain(Action<float[], int, long> accept)
        {
            while (true)
            {
                int frames, flags;
                long position, qpc;
                IntPtr data;
                Check(input.GetBuffer(out data, out frames, out flags, out position, out qpc), source);
                if (frames == 0) return; // AUDCLNT_S_BUFFER_EMPTY
                float[] samples;
                try
                {
                    samples = (flags & Silent) != 0 ? new float[frames] : format.Decode(data, frames);
                }
                finally { Check(input.ReleaseBuffer(frames), source); }

                // WASAPI supplies the first frame's performance counter in 100 ns units.
                long ticks = (flags & TimestampError) != 0 || qpc <= 0
                    ? 0 : (long)Math.Round(qpc * (Stopwatch.Frequency / 10000000.0));
                accept(samples, format.Rate, ticks);
            }
        }

        public void Dispose()
        {
            if (started)
            {
                try { client.Stop(); } catch { }
                started = false;
            }
            Release(input);
            input = null;
            Release(client);
            client = null;
        }

        static void Release(object instance)
        {
            if (instance == null) return;
            try { Marshal.ReleaseComObject(instance); } catch { }
        }

        static void Check(int hr, string source)
        {
            if (hr >= 0) return;
            string message;
            switch (unchecked((uint)hr))
            {
                case 0x80070490: // E_NOTFOUND
                case 0x88890004: // AUDCLNT_E_DEVICE_INVALIDATED
                case 0x88890026: // AUDCLNT_E_RESOURCES_INVALIDATED
                    message = "Устройство отключено или его настройки изменились. Подключите устройство и выберите его заново.";
                    break;
                case 0x80070005:
                    message = "Нет доступа. Проверьте разрешения Windows на использование микрофона классическими приложениями.";
                    break;
                case 0x8889000A:
                    message = "Другое приложение заняло устройство в монопольном режиме. Освободите его или выберите другое.";
                    break;
                case 0x88890010:
                    message = "Служба Windows Audio не запущена.";
                    break;
                case 0x88890008:
                    message = "Формат звука не поддерживается. Попробуйте выбрать другой формат в параметрах звука Windows.";
                    break;
                default:
                    message = "Не удалось получить звук с устройства. Проверьте подключение и параметры звука Windows.";
                    break;
            }
            throw new InvalidOperationException(source + ". " + message + " (0x" + hr.ToString("X8") + ")");
        }

        sealed class AudioFormat
        {
            public readonly int Rate;
            readonly int channels, bytesPerSample;
            readonly bool floating;
            byte[] buffer = new byte[0];

            public AudioFormat(IntPtr mix, string source)
            {
                // WAVEFORMATEX, with optional WAVEFORMATEXTENSIBLE subtype at byte 24.
                int tag = (ushort)Marshal.ReadInt16(mix, 0);
                channels = (ushort)Marshal.ReadInt16(mix, 2);
                Rate = Marshal.ReadInt32(mix, 4);
                int block = (ushort)Marshal.ReadInt16(mix, 12);
                int bits = (ushort)Marshal.ReadInt16(mix, 14);
                if (tag == 0xFFFE && (ushort)Marshal.ReadInt16(mix, 16) >= 22)
                {
                    Guid type = (Guid)Marshal.PtrToStructure(IntPtr.Add(mix, 24), typeof(Guid));
                    if (type == new Guid("00000001-0000-0010-8000-00AA00389B71")) tag = 1;
                    if (type == new Guid("00000003-0000-0010-8000-00AA00389B71")) tag = 3;
                }
                floating = tag == 3 && (bits == 32 || bits == 64);
                bool pcm = tag == 1 && (bits == 8 || bits == 16 || bits == 24 || bits == 32);
                bytesPerSample = bits / 8;
                if ((!pcm && !floating) || Rate <= 0 || channels == 0 || block != channels * bytesPerSample)
                    throw new InvalidOperationException(source + ". Устройство использует неподдерживаемый формат звука.");
            }

            public float[] Decode(IntPtr data, int frames)
            {
                int length = checked(frames * channels * bytesPerSample);
                if (buffer.Length < length) buffer = new byte[length];
                Marshal.Copy(data, buffer, 0, length);
                var mono = new float[frames];
                int offset = 0;
                for (int i = 0; i < frames; ++i)
                {
                    double sum = 0;
                    for (int c = 0; c < channels; ++c, offset += bytesPerSample)
                    {
                        if (floating)
                            sum += bytesPerSample == 4 ? BitConverter.ToSingle(buffer, offset) : BitConverter.ToDouble(buffer, offset);
                        else if (bytesPerSample == 2)
                            sum += BitConverter.ToInt16(buffer, offset) / 32768.0;
                        else if (bytesPerSample == 3)
                        {
                            // Left-align packed signed PCM to preserve the sign bit.
                            int sample = (buffer[offset] << 8) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 24);
                            sum += sample / 2147483648.0;
                        }
                        else if (bytesPerSample == 4)
                            sum += BitConverter.ToInt32(buffer, offset) / 2147483648.0;
                        else
                            sum += (buffer[offset] - 128) / 128.0;
                    }
                    mono[i] = Double.IsNaN(sum) ? 0f : (float)Math.Max(-1, Math.Min(1, sum / channels));
                }
                return mono;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey { public Guid Format; public int Id; }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        struct PropVariant
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public IntPtr Text;
        }

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant value);

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection collection);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int Item(int index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, out IAudioClient client);
            [PreserveSig] int OpenPropertyStore(int mode, out IPropertyStore store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetAt(int index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            [PreserveSig] int Initialize(int mode, int flags, long duration, long period, IntPtr format, IntPtr session);
            [PreserveSig] int GetBufferSize(out int frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out int frames);
            [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, out IAudioCaptureClient service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long position, out long qpc);
            [PreserveSig] int ReleaseBuffer(int frames);
        }
    }
}
