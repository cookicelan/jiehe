using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core
{
    public sealed class TdmsAudioPlaybackService : IDisposable
    {
        private const uint SndAsync = 0x0001;
        private const uint SndFilename = 0x00020000;
        private const uint RawDataIndexDouble = 0x00000014;
        private const uint DoubleDataType = 10;
        private const uint Int32DataType = 3;
        private const uint StringDataType = 0x20;
        private readonly object _syncRoot = new object();
        private string _currentWavePath;
        private long _generation;

        public Task<string> PlayAsync(string tdmsPath, double fullScaleG, CancellationToken cancellationToken)
        {
            long generation;
            lock (_syncRoot) generation = ++_generation;
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                TdmsChannelData channel = ReadChannelOne(tdmsPath);
                string wavePath = WriteWaveFile(channel, fullScaleG, cancellationToken);

                lock (_syncRoot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != _generation) throw new OperationCanceledException("回放已停止");
                    StopNoLock();
                    _currentWavePath = wavePath;
                    if (!PlaySound(wavePath, IntPtr.Zero, SndFilename | SndAsync))
                        throw new InvalidOperationException("系统音频播放失败。");
                }

                return wavePath;
            }, cancellationToken);
        }

        public void Stop()
        {
            lock (_syncRoot)
            {
                ++_generation;
                StopNoLock();
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void StopNoLock()
        {
            PlaySound(null, IntPtr.Zero, 0);
            _currentWavePath = null;
        }

        public static TdmsChannelData ReadChannelOne(string tdmsPath)
        {
            if (string.IsNullOrWhiteSpace(tdmsPath) || !File.Exists(tdmsPath))
                throw new FileNotFoundException("未找到TDMS文件。", tdmsPath);

            using (var stream = File.OpenRead(tdmsPath))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "TDSm")
                    throw new InvalidDataException("不是有效的TDMS文件。");

                reader.ReadUInt32();
                reader.ReadUInt32();
                reader.ReadUInt64();
                ulong rawDataOffset = reader.ReadUInt64();
                long metadataStart = stream.Position;
                long rawStart = metadataStart + checked((long)rawDataOffset);

                var objects = ReadObjects(reader, rawStart - metadataStart);
                var rawChannels = objects.FindAll(o => o.ValueCount > 0);
                if (rawChannels.Count == 0)
                    throw new InvalidDataException("TDMS文件中没有可回放的原始通道数据。");

                long rawPosition = rawStart;
                TdmsObject selected = rawChannels.Find(o => o.Path.IndexOf("'ch1'", StringComparison.OrdinalIgnoreCase) >= 0)
                    ?? rawChannels[0];
                double[] selectedData = null;

                foreach (TdmsObject channel in rawChannels)
                {
                    stream.Position = rawPosition;
                    int count = checked((int)channel.ValueCount);
                    double[] data = new double[count];
                    for (int i = 0; i < data.Length; i++)
                        data[i] = reader.ReadDouble();

                    if (ReferenceEquals(channel, selected))
                        selectedData = data;

                    rawPosition += checked((long)channel.ValueCount * sizeof(double));
                }

                double sampleRate = ResolveSampleRate(selected, objects);
                return new TdmsChannelData(selectedData ?? Array.Empty<double>(), sampleRate);
            }
        }

        private static List<TdmsObject> ReadObjects(BinaryReader reader, long metadataLength)
        {
            long metadataEnd = reader.BaseStream.Position + metadataLength;
            int objectCount = reader.ReadInt32();
            var objects = new List<TdmsObject>(objectCount);

            for (int i = 0; i < objectCount; i++)
            {
                var obj = new TdmsObject { Path = ReadTdmsString(reader) };
                uint rawIndex = reader.ReadUInt32();
                if (rawIndex == RawDataIndexDouble)
                {
                    uint dataType = reader.ReadUInt32();
                    int dimension = reader.ReadInt32();
                    if (dataType != DoubleDataType || dimension != 1)
                        throw new InvalidDataException("当前回放只支持本程序保存的double一维TDMS数据。");

                    obj.ValueCount = reader.ReadUInt64();
                }
                else if (rawIndex != uint.MaxValue)
                {
                    throw new InvalidDataException("当前回放只支持本程序保存的TDMS原始数据格式。");
                }

                int propertyCount = reader.ReadInt32();
                for (int p = 0; p < propertyCount; p++)
                {
                    string name = ReadTdmsString(reader);
                    obj.Properties[name] = ReadPropertyValue(reader);
                }

                objects.Add(obj);
            }

            if (reader.BaseStream.Position > metadataEnd)
                throw new InvalidDataException("TDMS元数据长度异常。");

            return objects;
        }

        private static string ReadTdmsString(BinaryReader reader)
        {
            int byteCount = reader.ReadInt32();
            if (byteCount < 0)
                throw new InvalidDataException("TDMS字符串长度异常。");

            return Encoding.UTF8.GetString(reader.ReadBytes(byteCount));
        }

        private static object ReadPropertyValue(BinaryReader reader)
        {
            uint dataType = reader.ReadUInt32();
            if (dataType == DoubleDataType)
                return reader.ReadDouble();
            if (dataType == Int32DataType)
                return reader.ReadInt32();
            if (dataType == StringDataType)
                return ReadTdmsString(reader);

            throw new InvalidDataException("TDMS属性类型暂不支持：" + dataType);
        }

        private static double ResolveSampleRate(TdmsObject channel, IList<TdmsObject> objects)
        {
            if (TryGetDouble(channel.Properties, "wf_increment", out double increment) && increment > 0)
                return ClampSampleRate(1.0 / increment);

            TdmsObject motor = null;
            foreach (TdmsObject obj in objects)
            {
                if (string.Equals(obj.Path, "/'Motor'", StringComparison.OrdinalIgnoreCase))
                {
                    motor = obj;
                    break;
                }
            }

            if (motor != null && TryGetDouble(motor.Properties, "sample_rate_hz", out double sampleRate) && sampleRate > 0)
                return ClampSampleRate(sampleRate);

            return 51200;
        }

        private static bool TryGetDouble(IDictionary<string, object> properties, string name, out double value)
        {
            if (properties.TryGetValue(name, out object raw) && raw is double doubleValue)
            {
                value = doubleValue;
                return true;
            }

            value = 0;
            return false;
        }

        private static double ClampSampleRate(double sampleRate)
        {
            if (double.IsNaN(sampleRate) || double.IsInfinity(sampleRate) || sampleRate <= 0)
                return 51200;

            if (sampleRate < 1000)
                return 1000;
            if (sampleRate > 192000)
                return 192000;

            return sampleRate;
        }

        private static string WriteWaveFile(TdmsChannelData channel, double fullScaleG, CancellationToken cancellationToken)
        {
            double scale = fullScaleG > 0 ? fullScaleG : 5.0;
            int sampleRate = (int)Math.Round(channel.SampleRate);
            string folder = Path.Combine(Path.GetTempPath(), "BRCMotorReplay");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "replay_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".wav");

            using (var stream = File.Create(path))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                int byteRate = sampleRate * 2;
                int dataLength = checked(channel.Samples.Length * 2);
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + dataLength);
                writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt "));
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(sampleRate);
                writer.Write(byteRate);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(dataLength);

                foreach (double sample in channel.Samples)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double clipped = Math.Max(-1.0, Math.Min(1.0, sample / scale));
                    writer.Write((short)Math.Round(clipped * short.MaxValue));
                }
            }

            return path;
        }

        [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PlaySound(string pszSound, IntPtr hmod, uint fdwSound);

        private sealed class TdmsObject
        {
            public string Path { get; set; }
            public ulong ValueCount { get; set; }
            public Dictionary<string, object> Properties { get; } = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        public sealed class TdmsChannelData
        {
            public TdmsChannelData(double[] samples, double sampleRate)
            {
                Samples = samples;
                SampleRate = sampleRate;
            }

            public double[] Samples { get; }
            public double SampleRate { get; }
        }
    }
}
