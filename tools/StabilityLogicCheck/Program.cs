using System.Xml.Serialization;
using BRCDAQdemo.Core.ViewModels;

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

var detector = new SensorStabilityDetector(5, 0.3, 0.1);
foreach (double value in new[] { -1.0, -0.8, -0.6, -0.4, -0.2 })
    detector.AddWindowMean(value);
Require(!detector.IsStable, "回零过程不应被判为稳定。");

foreach (double value in new[] { 0.10, 0.12, 0.11, 0.09, 0.10 })
    detector.AddWindowMean(value);
Require(detector.IsStable, "稳定序列应通过判定。");

Require(!detector.AddWindowMean(0.42), "超过直流限值后应立即退出稳定状态。");
Require(!detector.AddWindowMean(double.NaN), "无效数据不应通过判定。");

const string oldSettingsXml = "<AcquisitionSettings><AcquisitionSeconds>3</AcquisitionSeconds></AcquisitionSettings>";
var serializer = new XmlSerializer(typeof(AcquisitionSettings));
using var reader = new StringReader(oldSettingsXml);
var migrated = (AcquisitionSettings?)serializer.Deserialize(reader);
Require(migrated != null, "旧配置反序列化失败。");
Require(migrated!.MotorSpinupDelaySeconds == 5, "旧配置缺少新字段时应使用5秒默认值。");

Console.WriteLine("稳定判定与旧配置兼容性检查通过。");
