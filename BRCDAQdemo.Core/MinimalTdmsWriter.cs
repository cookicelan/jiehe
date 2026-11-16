using BRCDAQdemo.Core.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core
{
    public sealed class MinimalTdmsWriter : IAcquisitionFileWriter
    {
        private const uint TocMetaData = 1u << 1;
        private const uint TocNewObjList = 1u << 2;
        private const uint TocRawData = 1u << 3;
        private const uint TdmsVersion = 4713;
        private const uint RawDataIndexDouble = 0x00000014;
        private const uint Int32DataType = 3;
        private const uint DoubleDataType = 10;
        private const uint StringDataType = 0x20;

        public Task WriteAsync(string filePath, MotorDirection direction, string motorName, double sampleRate, IReadOnlyList<ScopeWindowViewModel.ChannelProperty> channels, IReadOnlyList<double[]> channelData, CancellationToken cancellationToken)
        {
            if (channels.Count != channelData.Count)
                throw new ArgumentException("通道数量与数据数量不一致。");

            Directory.CreateDirectory(Path.GetDirectoryName(filePath));

            using (var stream = File.Create(filePath))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                byte[] metadata = BuildMetadata(direction, motorName, sampleRate, channels, channelData);
                long rawDataLength = 0;
                for (int i = 0; i < channelData.Count; i++)
                    rawDataLength += channelData[i].LongLength * sizeof(double);

                writer.Write(Encoding.ASCII.GetBytes("TDSm"));
                writer.Write(TocMetaData | TocNewObjList | TocRawData);
                writer.Write(TdmsVersion);
                writer.Write((ulong)(metadata.LongLength + rawDataLength));
                writer.Write((ulong)metadata.LongLength);
                writer.Write(metadata);

                for (int i = 0; i < channelData.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double[] data = channelData[i];
                    for (int j = 0; j < data.Length; j++)
                        writer.Write(data[j]);
                }
            }

            return Task.CompletedTask;
        }

        private static byte[] BuildMetadata(MotorDirection direction, string motorName, double sampleRate, IReadOnlyList<ScopeWindowViewModel.ChannelProperty> channels, IReadOnlyList<double[]> channelData)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(2 + channels.Count);

                WriteObject(writer, "/", false, new Dictionary<string, object>
                {
                    { "motor_name", motorName ?? string.Empty },
                    { "direction", direction == MotorDirection.Forward ? "forward" : "reverse" },
                    { "created_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }
                });

                WriteObject(writer, "/'Motor'", false, new Dictionary<string, object>
                {
                    { "sample_rate_hz", sampleRate }
                });

                for (int i = 0; i < channels.Count; i++)
                {
                    var channel = channels[i];
                    WriteObject(writer, "/'Motor'/'ch" + channel.Id + "'", true, new Dictionary<string, object>
                    {
                        { "NI_ChannelName", "ch" + channel.Id },
                        { "unit_string", "g" },
                        { "wf_start_offset", 0.0 },
                        { "wf_increment", sampleRate <= 0 ? 0.0 : 1.0 / sampleRate },
                        { "wf_samples", channelData[i].Length },
                        { "NI_dBReference", 1.0 },
                        { "device_ch_name", "ch" + (channel.SourceChannelId > 0 ? channel.SourceChannelId : channel.Id) },
                        { "source_channel_id", channel.SourceChannelId > 0 ? channel.SourceChannelId : channel.Id },
                        { "station", channel.StationName },
                        { "sensitivity_mv_per_unit", channel.SensitivityMvPerUnit },
                        { "sample_count", channelData[i].Length }
                    }, channelData[i].LongLength);
                }

                writer.Flush();
                return stream.ToArray();
            }
        }

        private static void WriteObject(BinaryWriter writer, string path, bool hasRawData, IDictionary<string, object> properties, long valueCount = 0)
        {
            WriteString(writer, path);
            if (hasRawData)
            {
                writer.Write(RawDataIndexDouble);
                writer.Write(DoubleDataType);
                writer.Write(1);
                writer.Write((ulong)valueCount);
            }
            else
            {
                writer.Write(uint.MaxValue);
            }

            writer.Write(properties.Count);
            foreach (var property in properties)
            {
                WriteString(writer, property.Key);
                WritePropertyValue(writer, property.Value);
            }
        }

        private static void WritePropertyValue(BinaryWriter writer, object value)
        {
            if (value is double d)
            {
                writer.Write(DoubleDataType);
                writer.Write(d);
                return;
            }

            if (value is int i)
            {
                writer.Write(Int32DataType);
                writer.Write(i);
                return;
            }

            writer.Write(StringDataType);
            WriteString(writer, Convert.ToString(value) ?? string.Empty);
        }

        private static void WriteString(BinaryWriter writer, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
    }
}
