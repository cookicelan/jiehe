using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Xml;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Logging;

/// <summary>Small immutable report rows only. No waveform, audio or device work is done by this worker.</summary>
public sealed class DailyInspectionReport : IAsyncDisposable
{
    public sealed record Row(string CycleId, string DataName, CaptureLabels Labels, string Station,
        DateTimeOffset Started, string SvmDetail, double? SvmScore, string SvmVerdict,
        string DetrVerdict, string ForwardVerdict, string ReverseVerdict, string Verdict,
        string ForwardDirectory, string ReverseDirectory, string? Error);
    private sealed record Command(string Root, string? Day = null, Row? Row = null, TaskCompletionSource? Flushed = null);
    private readonly Channel<Command> commands=Channel.CreateBounded<Command>(new BoundedChannelOptions(256){SingleReader=true});
    private readonly Dictionary<string,string> dirty=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> warned=new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string> error;
    private readonly Task worker;
    private Task? disposal;
    public DailyInspectionReport(Action<string> error) {this.error=error;worker=Task.Run(WorkAsync);}
    public static string DayDirectory(string root,DateTimeOffset started)=>Path.Combine(root,"采集",started.ToString("yyyyMMdd",CultureInfo.InvariantCulture));
    public void Recover(string root)=>Send(new(root));
    public void Record(StationAnalysisResult result)
    {
        if(result.Request.Report is not {} context)return;
        var request=result.Request;var svm=result.Svm;
        string Verdict(bool value)=>value?"OK":"NG";
        var row=new Row(request.CycleId,context.DataName,context.Labels,request.Station+"工位",context.Started,
            svm.Error is null?svm.Detail:"未判定",svm.Score is {} score&&double.IsFinite(score)?score:null,
            svm.Error is null&&svm.Passed is {} passed?Verdict(passed):"未判定",
            Verdict(request.Forward.Passed&&request.Reverse.Passed),Verdict(request.Forward.Passed),Verdict(request.Reverse.Passed),
            result.Verdict,request.Forward.Directory,request.Reverse.Directory,svm.Error);
        Send(new(context.StorageRoot,context.Started.ToString("yyyyMMdd",CultureInfo.InvariantCulture),row));
    }
    public void RecordIncomplete(string cycleId,StationId station,StationReportContext context,IReadOnlyList<Jiehe.Algocade.Core.CaptureResult> captures,string failure)
    {
        var forward=captures.FirstOrDefault(x=>x.Direction==Jiehe.Algocade.Core.MotorDirection.Forward);
        var reverse=captures.FirstOrDefault(x=>x.Direction==Jiehe.Algocade.Core.MotorDirection.Reverse);
        string Verdict(bool? passed)=>passed is {} value?value?"OK":"NG":"未完成";
        bool ng=forward?.Passed==false||reverse?.Passed==false;
        var row=new Row(cycleId,context.DataName,context.Labels,station+"工位",context.Started,"未完成",null,"未完成",
            ng?"NG":"未完成",Verdict(forward?.Passed),Verdict(reverse?.Passed),ng?"NG":"未判定",forward?.Directory??"",reverse?.Directory??"",failure);
        Send(new(context.StorageRoot,context.Started.ToString("yyyyMMdd",CultureInfo.InvariantCulture),row));
    }
    private void Send(Command command)
    {if(!commands.Writer.TryWrite(command))error("每日推理结果表队列已满或已关闭，本条未写入汇总；请查看该轮inspection.json及错误日志。");}
    public async Task FlushAsync()
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await commands.Writer.WriteAsync(new("",Flushed:done));await done.Task;
    }
    private async Task WorkAsync()
    {
        await foreach(var command in commands.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if(command.Row is {} row)
                {
                    string journal=Path.Combine(command.Root,"logs",command.Day!,"判断记录.jsonl");
                    string workbook=Path.Combine(command.Root,"采集",command.Day!,"推理结果.xlsx");
                    WithLock(journal,()=>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
                        if(!ReadRows(journal).Any(x=>x.CycleId==row.CycleId))
                        {
                            using var file=new FileStream(journal,FileMode.Append,FileAccess.Write,FileShare.Read);
                            using var text=new StreamWriter(file,new UTF8Encoding(false),leaveOpen:true);
                            // A leading separator also isolates a partial last line left by a power loss.
                            text.WriteLine();text.WriteLine(JsonSerializer.Serialize(row));text.Flush();file.Flush(true);
                        }
                    });
                    dirty[workbook]=journal;
                }
                else if(command.Flushed is null)
                {
                    string logs=Path.Combine(command.Root,"logs");
                    if(Directory.Exists(logs))foreach(string day in Directory.EnumerateDirectories(logs))
                    {
                        string name=Path.GetFileName(day);
                        if(!DateOnly.TryParseExact(name,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))continue;
                        string journal=Path.Combine(day,"判断记录.jsonl");
                        if(File.Exists(journal))dirty[Path.Combine(command.Root,"采集",name,"推理结果.xlsx")]=journal;
                    }
                }
            }
            catch(Exception ex){error("每日推理结果明细保存/恢复失败："+ex);}
            ExportPending();
            command.Flushed?.TrySetResult();
        }
        ExportPending();
    }
    private List<Row> ReadRows(string path)
    {
        var rows=new Dictionary<string,Row>(StringComparer.Ordinal);
        if(!File.Exists(path))return [];
        int number=0;
        foreach(string line in File.ReadLines(path,Encoding.UTF8))
        {
            number++;if(string.IsNullOrWhiteSpace(line))continue;
            try
            {
                var row=JsonSerializer.Deserialize<Row>(line)??throw new JsonException("空记录");
                rows.TryAdd(row.CycleId,row);
            }
            catch(JsonException ex)
            {
                if(warned.Add(path+":"+number))error($"判断记录第{number}行损坏，已保留原文件并跳过该行：{path}；{ex.Message}");
            }
        }
        return rows.Values.ToList();
    }
    private void ExportPending()
    {
        foreach(var (path,journal) in dirty.ToArray())
        {
            try
            {
                WithLock(journal,()=>WriteWorkbook(path,journal,ReadRows(journal)));
                dirty.Remove(path);warned.Remove(path);
            }
            catch(Exception ex)
            {
                if(warned.Add(path))error($"每日推理结果Excel更新失败（可能正被Excel占用）：{path}；明细保留在{journal}，后续记录、收尾或下次启动时重试。{ex}");
            }
        }
    }
    private static void WithLock(string path,Action action)
    {
        string hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
        using var mutex=new Mutex(false,"JieheDailyReport_"+hash);
        bool entered=false;
        try
        {
            try{entered=mutex.WaitOne(TimeSpan.FromSeconds(10));}catch(AbandonedMutexException){entered=true;}
            if(!entered)throw new IOException("等待每日结果表写入锁超时。");
            action();
        }
        finally{if(entered)mutex.ReleaseMutex();}
    }
    public ValueTask DisposeAsync()=>new(disposal??=CloseAsync());
    private async Task CloseAsync(){commands.Writer.TryComplete();await worker.ConfigureAwait(false);}

    // Native .NET OOXML output keeps customer installations independent of Excel, Python and report packages.
    private const string MainNs="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly string[] Headers=["数据名字","原始标签","电机型号","产线","电机系列","工位","总判定","异常指数模型判定（SVM六段）","异常指数模型分数（SVM）",
        "突变异音模型判定（DETR）","突变异音正转判定","突变异音反转判定","采集时间","SVM判定","异常信息","检测编号"];
    private static void WriteWorkbook(string path,string journal,List<Row> rows)
    {
        if(File.Exists(path))
        {
            EditableDailyWorkbook.Append(path,journal,rows,Headers);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write))
            {
                using(var zip=new ZipArchive(file,ZipArchiveMode.Create,true))
                {
                    void Part(string name,string content){using var text=new StreamWriter(zip.CreateEntry(name).Open(),new UTF8Encoding(false));text.Write(content);}
                    Part("[Content_Types].xml","""
                        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>
                        """);
                    Part("_rels/.rels","""
                        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>
                        """);
                    Part("xl/workbook.xml","""
                        <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="推理结果" sheetId="1" r:id="rId1"/></sheets></workbook>
                        """);
                    Part("xl/_rels/workbook.xml.rels","""
                        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>
                        """);
                    Part("xl/styles.xml","""
                        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><numFmts count="2"><numFmt numFmtId="164" formatCode="yyyy-mm-dd hh:mm:ss"/><numFmt numFmtId="165" formatCode="0.000000"/></numFmts><fonts count="2"><font><sz val="11"/><name val="Microsoft YaHei"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Microsoft YaHei"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF263849"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="5"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf><xf numFmtId="164" fontId="0" fillId="0" borderId="0" applyNumberFormat="1"/><xf numFmtId="165" fontId="0" fillId="0" borderId="0" applyNumberFormat="1"/><xf numFmtId="49" fontId="0" fillId="0" borderId="0" applyNumberFormat="1" applyAlignment="1"><alignment horizontal="left" vertical="center" wrapText="1"/></xf></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
                        """);
                    using var xml=XmlWriter.Create(zip.CreateEntry("xl/worksheets/sheet1.xml").Open(),new XmlWriterSettings{Encoding=new UTF8Encoding(false),CloseOutput=true});
                    xml.WriteStartElement("worksheet",MainNs);
                    xml.WriteStartElement("sheetViews");xml.WriteStartElement("sheetView");xml.WriteAttributeString("workbookViewId","0");
                    xml.WriteStartElement("pane");xml.WriteAttributeString("ySplit","1");xml.WriteAttributeString("topLeftCell","A2");xml.WriteAttributeString("activePane","bottomLeft");xml.WriteAttributeString("state","frozen");xml.WriteEndElement();xml.WriteEndElement();xml.WriteEndElement();
                    xml.WriteStartElement("cols");
                    double[] widths=[62,12,20,16,16,10,12,26,24,24,22,22,24,12,65,55];
                    for(int i=0;i<widths.Length;i++){xml.WriteStartElement("col");xml.WriteAttributeString("min",(i+1).ToString());xml.WriteAttributeString("max",(i+1).ToString());xml.WriteAttributeString("width",widths[i].ToString(CultureInfo.InvariantCulture));xml.WriteAttributeString("customWidth","1");xml.WriteEndElement();}xml.WriteEndElement();
                    xml.WriteStartElement("sheetData");
                    void WriteRow(int index,object?[] cells,bool header=false)
                    {
                        xml.WriteStartElement("row");xml.WriteAttributeString("r",index.ToString());xml.WriteAttributeString("ht",header?"36":"30");xml.WriteAttributeString("customHeight","1");
                        for(int col=0;col<cells.Length;col++)
                        {
                            xml.WriteStartElement("c");xml.WriteAttributeString("r",$"{(char)('A'+col)}{index}");
                            object? cell=cells[col];string style=header?"1":cell is DateTime?"2":cell is double?"3":"4";xml.WriteAttributeString("s",style);
                            if(cell is double number){xml.WriteElementString("v",number.ToString("R",CultureInfo.InvariantCulture));}
                            else if(cell is DateTime date){xml.WriteElementString("v",date.ToOADate().ToString("R",CultureInfo.InvariantCulture));}
                            else{xml.WriteAttributeString("t","inlineStr");xml.WriteStartElement("is");xml.WriteStartElement("t");xml.WriteAttributeString("xml","space",null,"preserve");string text=cell?.ToString()??"";xml.WriteString(new string(text.Take(32767).Where(XmlConvert.IsXmlChar).ToArray()));xml.WriteEndElement();xml.WriteEndElement();}
                            xml.WriteEndElement();
                        }
                        xml.WriteEndElement();
                    }
                    WriteRow(1,Headers.Cast<object?>().ToArray(),true);int rowIndex=2;
                    foreach(var row in rows.OrderBy(x=>x.Started).ThenBy(x=>x.Station))WriteRow(rowIndex++,
                        [row.DataName,row.Labels.Quality,row.Labels.MotorModel,row.Labels.ProductionLine,row.Labels.MotorSeries,row.Station,row.Verdict,row.SvmDetail,row.SvmScore,
                        row.DetrVerdict,row.ForwardVerdict,row.ReverseVerdict,row.Started.DateTime,row.SvmVerdict,row.Error,row.CycleId]);
                    xml.WriteEndElement();xml.WriteStartElement("autoFilter");xml.WriteAttributeString("ref",$"A1:P{rows.Count+1}");xml.WriteEndElement();xml.WriteEndElement();
                }
                file.Flush(true);
            }
            File.Move(temp,path,true);
            EditableDailyWorkbook.SaveExported(journal,rows.Select(x=>x.CycleId));
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
