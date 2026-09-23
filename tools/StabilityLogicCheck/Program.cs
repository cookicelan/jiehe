using System.Xml.Serialization;
using BRCDAQdemo.Core.ViewModels;

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

int medianChecks = MedianChecks.Run();

const string oldSettingsXml = "<AcquisitionSettings><AcquisitionSeconds>3</AcquisitionSeconds></AcquisitionSettings>";
var serializer = new XmlSerializer(typeof(AcquisitionSettings));
using var reader = new StringReader(oldSettingsXml);
var migrated = (AcquisitionSettings?)serializer.Deserialize(reader);
Require(migrated != null, "旧配置反序列化失败。");
Require(migrated!.MotorSpinupDelaySeconds == 5, "旧配置缺少新字段时应使用5秒默认值。");

Console.WriteLine("PASS 旧配置兼容性");
Console.WriteLine($"TOTAL={medianChecks + 1} PASS={medianChecks + 1} FAIL=0 SKIP=0");
