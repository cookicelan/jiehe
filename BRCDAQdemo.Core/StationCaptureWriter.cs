using BRCDAQdemo.Core.Motion;
using BRCDAQdemo.Core.ViewModels;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core
{
    public static class StationCaptureWriter
    {
        public static ReadOnlyMemory<double> PhysicalBlock(Memory<double> buffer, int physicalChannel, int channelCount)
        {
            if (physicalChannel < 1 || physicalChannel > channelCount || buffer.Length % channelCount != 0)
                throw new ArgumentException("采集数据布局与物理通道不符。");
            int count = buffer.Length / channelCount;
            return buffer.Slice((physicalChannel - 1) * count, count);
        }
        public static string AnalysisInput(string original)
        {
            string candidate = Path.Combine(Path.GetDirectoryName(original) ?? string.Empty, "模型输入", Path.GetFileName(original));
            return File.Exists(candidate) ? candidate : original;
        }
        public static void MoveWithAnalysisInput(string source, string destination)
        {
            string input = AnalysisInput(source);
            if (input == source) { File.Move(source, destination); return; }
            string newInput = Path.Combine(Path.GetDirectoryName(destination), "模型输入", Path.GetFileName(destination));
            File.Move(input, newInput);
            try { File.Move(source, destination); }
            catch { File.Move(newInput, input); throw; }
        }
        public static async Task WriteAsync(IAcquisitionFileWriter writer, string path, MotorDirection direction, string motorName,
            double sampleRate, TestStation station, ScopeWindowViewModel.ChannelProperty channel, double[] values, CancellationToken token)
        {
            var map = StationIoMap.For(station);
            if (channel.Id != map.Channel) throw new ArgumentException("工位与物理采集通道不匹配。");
            var physical = new ScopeWindowViewModel.ChannelProperty
            { Id = channel.Id, SourceChannelId = channel.Id, StationName = station.ToString(), SensitivityMvPerUnit = channel.SensitivityMvPerUnit };
            // Original TDMS always retains its real CH1/CH2 identity. Never mix the idle station into model inputs.
            await writer.WriteAsync(path, direction, motorName, sampleRate, new[] { physical }, new[] { values }, token);
            if (station == TestStation.B)
            {
                var alias = new ScopeWindowViewModel.ChannelProperty
                { Id = 1, SourceChannelId = 2, StationName = "B", SensitivityMvPerUnit = channel.SensitivityMvPerUnit };
                string input = Path.Combine(Path.GetDirectoryName(path), "模型输入", Path.GetFileName(path));
                await writer.WriteAsync(input, direction, motorName, sampleRate, new[] { alias }, new[] { values }, token);
            }
        }
    }
}
