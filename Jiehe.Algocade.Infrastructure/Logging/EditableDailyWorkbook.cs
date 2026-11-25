using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Jiehe.Algocade.Infrastructure.Logging;

internal static class EditableDailyWorkbook
{
    private static readonly XNamespace SheetNs="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelationshipNs="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static string ExportFile(string journal)=>journal+".excel-export.json";

    // Exported identities also remember intentional row deletions and edits to the visible ID column.
    internal static void SaveExported(string journal,IEnumerable<string> ids)
    {
        string path=ExportFile(journal),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(ids.Distinct(StringComparer.Ordinal).ToArray()));
            File.Move(temp,path,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }

    internal static void Append(string path,string journal,List<DailyInspectionReport.Row> rows,string[] headers)
    {
        var exported=File.Exists(ExportFile(journal))
            ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllBytes(ExportFile(journal)))??throw new InvalidDataException("Excel导出编号记录为空。")
            : new HashSet<string>(StringComparer.Ordinal);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            // Hold the original open until atomic replacement. Other processes cannot save over our snapshot.
            using var source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            var originalWriteTime=File.GetLastWriteTimeUtc(path);
            long originalLength=source.Length;
            using var zip=new ZipArchive(source,ZipArchiveMode.Read,true);
            var workbook=Load(zip,"xl/workbook.xml");
            var sheets=workbook.Root!.Element(SheetNs+"sheets")!.Elements(SheetNs+"sheet").ToArray();
            var sheet=sheets.SingleOrDefault(x=>(string?)x.Attribute("name")=="推理结果")
                ?? (sheets.Length==1?sheets[0]:throw new InvalidDataException("找不到推理结果工作表，请保留该工作表或联系维护人员。"));
            string relation=(string?)sheet.Attribute(RelationshipNs+"id")??throw new InvalidDataException("工作表缺少关联编号。");
            string sheetPath=RelatedPart(zip,"xl/workbook.xml",relation);
            var document=Load(zip,sheetPath);
            var data=document.Root!.Element(SheetNs+"sheetData")??throw new InvalidDataException("工作表缺少数据区。");
            var existing=data.Elements(SheetNs+"row").ToArray();
            var header=existing.FirstOrDefault()??throw new InvalidDataException("结果表缺少表头。");
            string[] shared=zip.GetEntry("xl/sharedStrings.xml") is null?[]:
                Load(zip,"xl/sharedStrings.xml").Root!.Elements(SheetNs+"si").Select(x=>string.Concat(x.Descendants(SheetNs+"t").Select(t=>t.Value))).ToArray();
            var columns=ResolveColumns(header,headers,shared);
            foreach(var row in existing.Skip(1))
            {
                var cell=row.Elements(SheetNs+"c").FirstOrDefault(x=>Column(x)==columns[15]);
                string id=cell is null?"":Text(cell,shared);
                if(id.Length>0)exported.Add(id);
            }
            var added=rows.Where(x=>!exported.Contains(x.CycleId)).OrderBy(x=>x.Started).ThenBy(x=>x.Station).ToArray();
            if(added.Length==0)
            {
                SaveExported(journal,exported);
                return;
            }
            int last=existing.Select(RowNumber).DefaultIfEmpty(1).Max();
            if(last+added.Length>1_048_576)throw new InvalidDataException("Excel已达到单表行数上限。");
            var styles=new Dictionary<string,string>();
            foreach(var row in existing.Skip(1))foreach(var cell in row.Elements(SheetNs+"c"))
                styles[Column(cell)]=(string?)cell.Attribute("s")??"0";
            bool date1904=(string?)workbook.Root!.Element(SheetNs+"workbookPr")?.Attribute("date1904") is "1" or "true";
            foreach(var row in added)
            {
                int number=++last;
                var element=new XElement(SheetNs+"row",new XAttribute("r",number),new XAttribute("ht","30"),new XAttribute("customHeight","1"));
                object?[] values=[row.DataName,row.Labels.Quality,row.Labels.MotorModel,row.Labels.ProductionLine,row.Labels.MotorSeries,
                    row.Station,row.Verdict,row.SvmDetail,row.SvmScore,row.DetrVerdict,row.ForwardVerdict,row.ReverseVerdict,
                    row.Started.DateTime,row.SvmVerdict,row.Error,row.CycleId];
                foreach(int i in Enumerable.Range(0,values.Length).OrderBy(i=>ColumnNumber(columns[i])))
                {
                    var cell=new XElement(SheetNs+"c",new XAttribute("r",columns[i]+number));
                    string style=styles.GetValueOrDefault(columns[i],i==8?"3":i==12?"2":"4");
                    cell.SetAttributeValue("s",style);
                    if(values[i] is double value)cell.Add(new XElement(SheetNs+"v",value.ToString("R",CultureInfo.InvariantCulture)));
                    else if(values[i] is DateTime date)cell.Add(new XElement(SheetNs+"v",(date.ToOADate()-(date1904?1462:0)).ToString("R",CultureInfo.InvariantCulture)));
                    else
                    {
                        cell.SetAttributeValue("t","inlineStr");
                        string text=new((values[i]?.ToString()??"").Take(32767).Where(XmlConvert.IsXmlChar).ToArray());
                        cell.Add(new XElement(SheetNs+"is",new XElement(SheetNs+"t",new XAttribute(XNamespace.Xml+"space","preserve"),text)));
                    }
                    element.Add(cell);
                }
                data.Add(element);exported.Add(row.CycleId);
            }
            ExtendRange(document.Root.Element(SheetNs+"autoFilter"),last);
            var dimension=document.Root.Element(SheetNs+"dimension");
            if(dimension is not null)ExtendRange(dimension,last);
            source.Position=0;
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                source.CopyTo(file);file.Position=0;
                using(var updated=new ZipArchive(file,ZipArchiveMode.Update,true))
                {
                    Replace(updated,sheetPath,document);
                    foreach(var table in document.Descendants(SheetNs+"tablePart"))
                    {
                        string id=(string?)table.Attribute(RelationshipNs+"id")??throw new InvalidDataException("表格缺少关联编号。");
                        string tablePath=RelatedPart(updated,sheetPath,id);
                        var tableDoc=Load(updated,tablePath);
                        ExtendRange(tableDoc.Root,last);ExtendRange(tableDoc.Root!.Element(SheetNs+"autoFilter"),last);
                        Replace(updated,tablePath,tableDoc);
                    }
                }
                file.Flush(true);
            }
            // Windows replacement needs to reopen the target for writing. Release our read lock only
            // after the complete new package is durable, then check for an intervening editor save.
            zip.Dispose();source.Dispose();
            var current=new FileInfo(path);
            if(current.Length!=originalLength||current.LastWriteTimeUtc!=originalWriteTime)
                throw new IOException("Excel在追加期间被修改，稍后将读取最新文件重试。");
            File.Move(temp,path,true);
            SaveExported(journal,exported);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }

    private static XDocument Load(ZipArchive zip,string part)
    {
        using var stream=(zip.GetEntry(part)??throw new InvalidDataException("Excel缺少必要部件："+part)).Open();
        return XDocument.Load(stream,LoadOptions.PreserveWhitespace);
    }
    private static void Replace(ZipArchive zip,string part,XDocument document)
    {
        zip.GetEntry(part)?.Delete();
        using var stream=zip.CreateEntry(part).Open();
        using var writer=XmlWriter.Create(stream,new XmlWriterSettings{Encoding=new UTF8Encoding(false)});
        document.Save(writer);
    }
    private static string RelatedPart(ZipArchive zip,string owner,string id)
    {
        int slash=owner.LastIndexOf('/');string directory=owner[..(slash+1)];
        var relations=Load(zip,directory+"_rels/"+owner[(slash+1)..]+".rels");
        var relation=relations.Root!.Elements().Single(x=>(string?)x.Attribute("Id")==id);
        if((string?)relation.Attribute("TargetMode")=="External")throw new InvalidDataException("Excel关联部件不能为外部文件。");
        string target=(string?)relation.Attribute("Target")??throw new InvalidDataException("Excel部件路径缺失。");
        return Uri.UnescapeDataString(new Uri(new Uri("https://xlsx.local/"+owner),target).AbsolutePath.TrimStart('/'));
    }
    private static string[] ResolveColumns(XElement header,string[] headers,string[] shared)
    {
        var cells=header.Elements(SheetNs+"c").ToArray();
        string[] result=new string[headers.Length];
        for(int i=0;i<headers.Length;i++)
        {
            var matches=cells.Where(c=>NormalizeHeader(Text(c,shared))==headers[i]).ToArray();
            if(matches.Length>1)throw new InvalidDataException("Excel表头有重复列："+headers[i]);
            result[i]=matches.Length==1?Column(matches[0]):((char)('A'+i)).ToString();
        }
        if(result.Distinct().Count()!=headers.Length)throw new InvalidDataException("Excel表头位置存在歧义，请保留原有列名以支持调整列顺序。");
        return result;
    }

    private static string NormalizeHeader(string header) => header switch
    {
        "异常指数模型判定（SVM六段）" => "综合指标分类六段结果",
        "异常指数模型分数（SVM）" => "综合指标分类分数",
        "突变异音模型判定（DETR）" => "目标检测判定",
        "突变异音正转判定" => "目标检测正转判定",
        "突变异音反转判定" => "目标检测反转判定",
        "SVM判定" => "综合指标分类判定",
        _ => header
    };
    private static string Text(XElement cell,string[] shared)
    {
        if((string?)cell.Attribute("t")=="s")return shared[int.Parse(cell.Element(SheetNs+"v")!.Value,CultureInfo.InvariantCulture)];
        if((string?)cell.Attribute("t")=="inlineStr")return string.Concat(cell.Element(SheetNs+"is")!.Descendants(SheetNs+"t").Select(t=>t.Value));
        return cell.Element(SheetNs+"v")?.Value??"";
    }
    private static string Column(XElement cell)=>new(((string?)cell.Attribute("r")??throw new InvalidDataException("Excel单元格坐标缺失。")).TakeWhile(char.IsLetter).ToArray());
    private static int ColumnNumber(string column)=>column.Aggregate(0,(value,c)=>value*26+c-'A'+1);
    private static int RowNumber(XElement row)=>int.Parse((string?)row.Attribute("r")??throw new InvalidDataException("Excel行号缺失。"),CultureInfo.InvariantCulture);
    private static void ExtendRange(XElement? element,int last)
    {
        if(element?.Attribute("ref") is not {} reference)return;
        string range=reference.Value;string end=range[(range.LastIndexOf(':')+1)..];
        string column=new(end.TakeWhile(char.IsLetter).ToArray());
        if(column.Length==0)throw new InvalidDataException("Excel范围坐标无效。");
        string start=range.Contains(':')?range[..(range.LastIndexOf(':')+1)]:range+":";
        reference.Value=start+column+Math.Max(last,int.Parse(end[column.Length..],CultureInfo.InvariantCulture));
    }
}
