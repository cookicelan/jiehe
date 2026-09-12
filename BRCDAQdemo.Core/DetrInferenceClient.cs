using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core
{
    public sealed class DetrInferenceClient : IDisposable
    {
        public const string PackageName = "ImpactModel";
        public const string ModelSha256 = "6BB9ABA4D6888932CAC4F2B414E5A69816F5E6D4E41C5DA2322326129E03A227";
        private readonly Action<string> _log;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private Process _process;
        private bool _disposed;
        private string _lastError = string.Empty;
        private DetrResponse _ready;
        private string PackageDirectory => Path.Combine(AppContext.BaseDirectory, PackageName);

        public DetrInferenceClient(Action<string> log) { _log = log; }

        public async Task<DetrResponse> WarmupAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try { await EnsureProcessAsync(cancellationToken); return _ready; }
            finally { _gate.Release(); }
        }

        public async Task<DetrResponse> InferPairAsync(string forward, string reverse, string outputDirectory, CancellationToken cancellationToken)
        {
            using var diagnosticTiming = AcquisitionDiagnostics.Measure("impact.inference");
            await _gate.WaitAsync(cancellationToken);
            try
            {
                Process process = await EnsureProcessAsync(cancellationToken);
                var request = new DetrRequest { Forward = forward, Reverse = reverse, OutputDirectory = outputDirectory, Sha256 = ModelSha256 };
                using (var stream = new MemoryStream())
                {
                    new DataContractJsonSerializer(typeof(DetrRequest)).WriteObject(stream, request);
                    stream.WriteByte(10);
                    byte[] payload = stream.ToArray();
                    await process.StandardInput.BaseStream.WriteAsync(payload, 0, payload.Length, cancellationToken);
                    await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
                }
                DetrResponse response = await ReadResponseAsync(process, cancellationToken);
                VerifyIdentity(response);
                if ((response.Result != "OK" && response.Result != "NG")
                    || (response.ForwardResult != "OK" && response.ForwardResult != "NG")
                    || (response.ReverseResult != "OK" && response.ReverseResult != "NG")
                    || !ValidConfidence(response.ForwardConfidence) || !ValidConfidence(response.ReverseConfidence))
                    throw new InvalidDataException("突变异音检测返回的结果无效。");
                return response;
            }
            catch { ResetProcess(); throw; }
            finally { _gate.Release(); }
        }

        private static bool ValidConfidence(double value) => !double.IsNaN(value) && value >= 0 && value <= 1;

        private async Task<Process> EnsureProcessAsync(CancellationToken cancellationToken)
        {
            if (!ImpactDetectionPolicy.Enabled)
                throw new InvalidOperationException("对照版已停用突变异音模型，不启动检测进程。");
            if (_disposed) throw new ObjectDisposedException(nameof(DetrInferenceClient));
            if (_process != null && !_process.HasExited) return _process;
            ResetProcess();
            if (!Directory.Exists(PackageDirectory) || Directory.GetFiles(PackageDirectory, "inspection_runtime*.pyd").Length != 1)
                throw new FileNotFoundException("缺少突变异音检测组件，请完整复制发布目录。");
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("BRC_DETR_PYTHON") ?? "python",
                Arguments = "-u -c \"import inspection_runtime; inspection_runtime.run('detect')\"",
                WorkingDirectory = PackageDirectory,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            start.EnvironmentVariables["PYTHONUTF8"] = "1";
            var process = new Process { StartInfo = start };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) { _lastError = e.Data; _log("突变异音检测组件输出：" + e.Data); }
            };
            _lastError = string.Empty;
            _process = process;
            try
            {
                _log("突变异音检测模型正在载入并预热。");
                process.Start();
                AcquisitionDiagnostics.TrackProcess(process, "impact-model");
                process.BeginErrorReadLine();
                _ready = await ReadResponseAsync(process, cancellationToken);
                if (!_ready.Ready) throw new InvalidDataException("突变异音检测模型未完成预热。");
                VerifyIdentity(_ready);
                _log("突变异音检测模型预热完毕。");
                return process;
            }
            catch { ResetProcess(); throw; }
        }

        private void VerifyIdentity(DetrResponse response)
        {
            string expected = Path.Combine(PackageDirectory, "models", "model.pth");
            if (string.IsNullOrWhiteSpace(response.ModelFile)
                || !string.Equals(Path.GetFullPath(response.ModelFile), expected, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(response.Sha256, ModelSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("突变异音检测模型版本不匹配，请使用本次发布指定的模型。");
        }

        private async Task<DetrResponse> ReadResponseAsync(Process process, CancellationToken cancellationToken)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                using (deadline.Token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch { } }))
                {
                    string json = await process.StandardOutput.ReadLineAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new TimeoutException("突变异音检测等待超过120秒，请检查运行环境。");
                    if (string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException("突变异音检测组件已退出：" + _lastError);
                    using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    {
                        var result = (DetrResponse)new DataContractJsonSerializer(typeof(DetrResponse)).ReadObject(stream);
                        if (!string.IsNullOrWhiteSpace(result.Error)) throw new InvalidOperationException(result.Error);
                        return result;
                    }
                }
            }
        }

        private void ResetProcess()
        {
            var process = _process;
            _process = null;
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); } catch { }
            process.Dispose();
        }

        public void Dispose() { _disposed = true; ResetProcess(); }

        [DataContract]
        private sealed class DetrRequest
        {
            [DataMember(Name = "forward_tdms")] public string Forward { get; set; }
            [DataMember(Name = "reverse_tdms")] public string Reverse { get; set; }
            [DataMember(Name = "output_dir")] public string OutputDirectory { get; set; }
            [DataMember(Name = "expected_model_sha256")] public string Sha256 { get; set; }
        }
    }

    [DataContract]
    public sealed class DetrResponse
    {
        [DataMember(Name = "ready")] public bool Ready { get; set; }
        [DataMember(Name = "result")] public string Result { get; set; }
        [DataMember(Name = "forward_result")] public string ForwardResult { get; set; }
        [DataMember(Name = "reverse_result")] public string ReverseResult { get; set; }
        [DataMember(Name = "forward_confidence")] public double ForwardConfidence { get; set; }
        [DataMember(Name = "reverse_confidence")] public double ReverseConfidence { get; set; }
        [DataMember(Name = "forward_image")] public string ForwardImage { get; set; }
        [DataMember(Name = "reverse_image")] public string ReverseImage { get; set; }
        [DataMember(Name = "model_file")] public string ModelFile { get; set; }
        [DataMember(Name = "model_sha256")] public string Sha256 { get; set; }
        [DataMember(Name = "device")] public string Device { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "warning")] public string Warning { get; set; }
    }
}
