using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core.ViewModels
{
    public partial class ScopeWindowViewModel
    {
        private DetrInferenceClient _detrClient;
        private DetrResponse _lastDetrResponse;
        private string _detrWorkbookStatus = "未执行";
        private DetrInferenceClient DetrClient => _detrClient ??= new DetrInferenceClient(AddLog);

        [ObservableProperty] private string detrModelStateText = "等待载入";
        [ObservableProperty] private string detrModelDetailText = string.Empty;
        [ObservableProperty] private string detrResultText = "等待生成";
        [ObservableProperty] private string detrForwardText = "--";
        [ObservableProperty] private string detrReverseText = "--";
        [ObservableProperty] private string detrForwardImagePath = string.Empty;
        [ObservableProperty] private string detrReverseImagePath = string.Empty;
        [ObservableProperty] private bool detrBusy;

        private async Task WarmupDetrModelAsync()
        {
            if (!ImpactDetectionPolicy.Enabled)
            {
                ResetDetrResults();
                AddLog("对照版已停用突变异音模型：不加载、不预热、不推理。");
                return;
            }
            try
            {
                DetrModelStateText = "正在准备";
                var ready = await DetrClient.WarmupAsync(CancellationToken.None);
                DetrModelStateText = "已就绪";
                DetrModelDetailText = ready.ModelFile + Environment.NewLine + "SHA256: " + ready.Sha256;
            }
            catch (Exception ex)
            {
                DetrModelStateText = "载入失败";
                DetrModelDetailText = ex.Message;
                AddLog("突变异音检测模型预热失败：" + ex.Message);
            }
        }

        private void ResetDetrResults()
        {
            _lastDetrResponse = null;
            _detrWorkbookStatus = "未执行";
            DetrResultText = "等待生成";
            DetrForwardText = "--";
            DetrReverseText = "--";
            DetrForwardImagePath = string.Empty;
            DetrReverseImagePath = string.Empty;
            if (!ImpactDetectionPolicy.Enabled)
            {
                _detrWorkbookStatus = "已停用";
                DetrModelStateText = "已停用（对照版）";
                DetrModelDetailText = "本版仅运行异常指数模型，突变异音模型不启动。";
                DetrResultText = "已停用（对照版）";
                DetrForwardText = DetrReverseText = "已停用";
            }
        }

        private async Task RunDetrPairAsync(string forward, string reverse, CancellationToken cancellationToken)
        {
            if (!ImpactDetectionPolicy.Enabled)
            {
                ResetDetrResults();
                DetrBusy = false;
                AddLog("对照版跳过突变异音推理。");
                return;
            }
            DetrBusy = true;
            ResetDetrResults();
            DetrResultText = "等待生成";
            try
            {
                string output = Path.Combine(GetCaptureOutputFolder(forward), "突变异音检测",
                    SanitizeFileName(BuildPairDataName(forward, reverse)));
                var result = await DetrClient.InferPairAsync(StationCaptureWriter.AnalysisInput(forward),
                    StationCaptureWriter.AnalysisInput(reverse), output, cancellationToken);
                _lastDetrResponse = result;
                _detrWorkbookStatus = result.Result;
                DetrModelStateText = "已就绪";
                DetrModelDetailText = result.ModelFile + Environment.NewLine + "SHA256: " + result.Sha256;
                DetrResultText = result.Result;
                DetrForwardText = result.ForwardResult;
                DetrReverseText = result.ReverseResult;
                DetrForwardImagePath = result.ForwardImage;
                DetrReverseImagePath = result.ReverseImage;
                AddLog("突变异音检测完成：" + result.Result + "；正转 " + DetrForwardText + "；反转 " + DetrReverseText);
                if (!string.IsNullOrWhiteSpace(result.Warning)) AddLog(result.Warning);
            }
            catch (OperationCanceledException)
            {
                _detrWorkbookStatus = "已取消";
                DetrResultText = "等待生成";
                DetrForwardText = DetrReverseText = "已取消";
            }
            catch (Exception ex)
            {
                _detrWorkbookStatus = "检测失败";
                DetrResultText = "等待生成";
                DetrForwardText = DetrReverseText = "检测失败";
                DetrModelDetailText = ex.Message;
                AddLog("突变异音检测失败：" + ex.Message);
            }
            finally { DetrBusy = false; }
        }
    }
}
