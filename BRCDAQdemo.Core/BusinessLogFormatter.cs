using System;
using System.Text.RegularExpressions;

namespace BRCDAQdemo.Core
{
    public static class BusinessLogFormatter
    {
        public static string Format(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return null;
            bool processOutput = Regex.IsMatch(message, @"^(训练程序|推理服务(输出)?|六段时域增强模型服务|突变异音检测组件输出|.*模型脚本)：");
            if (processOutput)
            {
                if (Regex.IsMatch(message, "ModuleNotFoundError|No module named", RegexOptions.IgnoreCase))
                    return "模型运行组件缺失，请运行发布目录中的环境安装工具。";
                if (Regex.IsMatch(message, "InconsistentVersionWarning|Trying to unpickle", RegexOptions.IgnoreCase))
                    return "模型运行环境版本不匹配，请检查配套环境。";
                if (Regex.IsMatch(message, "DLL load|Visual C\\+\\+|WinError 126", RegexOptions.IgnoreCase))
                    return "模型运行库加载失败，请检查系统运行库是否完整。";
                if (Regex.IsMatch(message, "Error|Exception|失败", RegexOptions.IgnoreCase))
                    return "模型处理出现异常，请检查数据、模型文件和运行环境。";
                // Protocol output and dependency diagnostics are not operator-facing progress.
                return null;
            }

            string text = message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
            text = Regex.Replace(text, @"(?:RT[- ]?)?DETR(?:[ _.-]*(?:ResNet)?R?101)?", "目标检测", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"SVM\s*分数", "综合指标分类分数", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"SVM", "综合指标分类", RegexOptions.IgnoreCase);
            text = text.Replace("六段时域增强模型", "异常指数模型")
                .Replace("自训练六段阈值模型", "自训练异常指数模型")
                .Replace("自训练六段模型", "自训练异常指数模型")
                .Replace("当前六段模型", "异常指数模型")
                .Replace("六段模型", "异常指数模型")
                .Replace("模型脚本", "模型")
                .Replace("常驻服务", "组件")
                .Replace("推理服务", "模型组件")
                .Replace("Python", "模型组件")
                .Replace("DC ", "直流偏移 ")
                .Replace("AC RMS ", "有效振幅 ")
                .Replace("AC P95 ", "常见振幅 ")
                .Replace("AC Peak ", "峰值 ");
            text = Regex.Replace(text, @"[A-Za-z]:[\\/][^\r\n；，""<>]*?\.(?:pyc|py|joblib|pth)\b", "模型文件", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"[A-Za-z_][A-Za-z0-9_.-]*\.(?:pyc|py|joblib|pth)\b", "模型文件", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"[；，]?\s*(?:SHA256|设备|device)\s*[:=：].*$", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"cuda(?::\d+)?|resnet\d+|rtdetr|sklearn|ultralytics", "运行组件", RegexOptions.IgnoreCase);
            if (Regex.IsMatch(text, "ModuleNotFoundError|No module named", RegexOptions.IgnoreCase))
                return "模型运行组件缺失，请运行发布目录中的环境安装工具。";
            return text.Replace("异常指数模型", "综合指标分类")
                .Replace("异常指数", "综合指标分类分数")
                .Replace("突变异音检测模型", "目标检测")
                .Replace("突变异音检测", "目标检测")
                .Replace("突变异音模型", "目标检测");
        }
    }
}
