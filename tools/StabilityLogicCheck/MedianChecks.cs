using BRCDAQdemo.Core.ViewModels;

static class MedianChecks
{
    public static int Run()
    {
        int passed = 0;
        void Test(string name, Action run) { run(); passed++; Console.WriteLine("PASS " + name); }
        void Require(bool value) { if (!value) throw new Exception("条件不满足"); }
        double[] Block(params double[] medians) => medians.SelectMany(v => Enumerable.Repeat(v, 10)).ToArray();
        var detector = new SensorStabilityDetector();
        Test("首个0.3秒通过且不修改输入", () => {
            var x = Block(.01, .015, .02); var copy = x.ToArray();
            Require(detector.Evaluate(x,10,100) && x.SequenceEqual(copy));
        });
        Test("不足0.3秒拒绝", () => {
            bool rejected=false; try { detector.Evaluate(Block(0,0),10,100); } catch(ArgumentException) { rejected=true; }
            Require(rejected);
        });
        Test("回零趋势拒绝", () => Require(!detector.Evaluate(Block(-.10,-.05,0),10,100)));
        Test("首尾相同但中间突起拒绝", () => Require(!detector.Evaluate(Block(0,.1,0),10,100)));
        Test("高偏置水平平台拒绝", () => Require(!detector.Evaluate(Block(.31,.31,.31),10,100)));
        Test("零中位数大振动由RMS拒绝", () => Require(!detector.Evaluate(Enumerable.Range(0,30).Select(i=>i%2==0 ? 1d : -1d).ToArray(),10,100)));
        Test("强脉冲由每窗RMS拒绝", () => { var x=new double[30]; x[4]=2; Require(!detector.Evaluate(x,10,100)); });
        Test("阈值边界允许", () => { Require(detector.Evaluate(Block(.3,.3,.3),10,100)); Require(detector.Evaluate(Block(0,.01,.02),10,100)); });
        Test("斜率略超阈值拒绝", () => Require(!detector.Evaluate(Block(0,.01001,.02),10,100)));
        Test("非有限采样拒绝且下块恢复", () => {
            foreach(var v in new[]{double.NaN,double.PositiveInfinity,double.NegativeInfinity}) {
                var x=new double[30]; x[13]=v; Require(!detector.Evaluate(x,10,100)); Require(detector.Evaluate(new double[30],10,100));
            }
        });
        Test("偶数窗中位数取中间两值平均", () => {
            var x=Enumerable.Range(0,30).Select(i=>i%2==0 ? -.1 : .1).ToArray();
            Require(detector.Evaluate(x,10,100) && detector.LatestMedian==0);
        });
        Test("奇数窗及实际采样时间", () => Require(detector.Evaluate(new[]{0d,0,0,.015,.015,.015,.03,.03,.03},3,20)));
        Test("非法采样率拒绝", () => {
            foreach(var rate in new[]{0d,-1,double.NaN,double.PositiveInfinity}) {
                bool rejected=false; try { detector.Evaluate(new double[30],10,rate); } catch(ArgumentException) { rejected=true; }
                Require(rejected);
            }
        });
        return passed;
    }
}
