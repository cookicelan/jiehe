using System.Collections.Concurrent;
using System.IO.Compression;
using System.Xml.Linq;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Logging;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class EditableDailyReportTests
{
    private static readonly XNamespace Ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static void Edit(string path,Action<XDocument> edit)
    {
        using var zip=ZipFile.Open(path,ZipArchiveMode.Update);
        XDocument document;
        using(var stream=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())document=XDocument.Load(stream);
        edit(document);zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
        using var target=zip.CreateEntry("xl/worksheets/sheet1.xml").Open();document.Save(target);
    }
    private static XElement Cell(XDocument document,string address)=>document.Descendants(Ns+"c").Single(c=>(string?)c.Attribute("r")==address);
    private static XElement TextCell(string address,string text)=>new(Ns+"c",new XAttribute("r",address),new XAttribute("t","inlineStr"),new XElement(Ns+"is",new XElement(Ns+"t",text)));
    private static void EditPart(ZipArchive zip,string name,Action<XDocument> action)
    {
        XDocument document;
        using(var stream=zip.GetEntry(name)!.Open())document=XDocument.Load(stream);
        action(document);zip.GetEntry(name)!.Delete();using var output=zip.CreateEntry(name).Open();document.Save(output);
    }

    [Fact] public async Task EditedValuesFormatsFormulaExtraColumnsAndWorkbookPartsSurviveAppend()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();
        await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(DailyInspectionReportTests.Result(temp));await report.FlushAsync();string path=DailyInspectionReportTests.Workbook(temp);
        Edit(path,document=>
        {
            Cell(document,"B2").ReplaceWith(TextCell("B2","人工复判NG"));
            Cell(document,"G2").ReplaceWith(TextCell("G2","已复核"));
            Cell(document,"P2").ReplaceWith(TextCell("P2","手动编号"));
            Cell(document,"A1").ReplaceWith(TextCell("A1","自定义标题"));
            document.Descendants(Ns+"row").Last().SetAttributeValue("ht","75");
            document.Descendants(Ns+"col").First().SetAttributeValue("width","99");
            document.Descendants(Ns+"row").First().Add(TextCell("Q1","备注"));
            document.Descendants(Ns+"row").Last().Add(new XElement(Ns+"c",new XAttribute("r","Q2"),new XElement(Ns+"f","1+2"),new XElement(Ns+"v","3")));
        });
        using(var zip=ZipFile.Open(path,ZipArchiveMode.Update))
        {using var writer=new StreamWriter(zip.CreateEntry("customXml/manual-notes.xml").Open());writer.Write("<notes>人工备注</notes>");}
        report.Record(DailyInspectionReportTests.Result(temp,"two",StationId.B));await report.FlushAsync();
        Assert.True(errors.IsEmpty,string.Join(Environment.NewLine,errors));
        var rows=DailyInspectionReportTests.Cells(path);Assert.Equal(3,rows.Count);
        Assert.Equal("人工复判NG",rows[1]["B"]);Assert.Equal("已复核",rows[1]["G"]);Assert.Equal("手动编号",rows[1]["P"]);
        Assert.Equal("自定义标题",rows[0]["A"]);Assert.Equal("two",rows[2]["P"]);Assert.Equal("B工位",rows[2]["F"]);
        using(var zip=ZipFile.OpenRead(path))
        {
            using var part=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();var document=XDocument.Load(part);
            Assert.Equal("1+2",Cell(document,"Q2").Element(Ns+"f")!.Value);
            Assert.Equal("75",document.Descendants(Ns+"row").ElementAt(1).Attribute("ht")!.Value);
            Assert.Equal("99",document.Descendants(Ns+"col").First().Attribute("width")!.Value);
            using var notes=new StreamReader(zip.GetEntry("customXml/manual-notes.xml")!.Open());Assert.Contains("人工备注",notes.ReadToEnd());
        }
        Assert.Empty(errors);
    }

    [Fact] public async Task RecoveryPreservesDeletedRowsEditedIdsAndDoesNotRewriteWorkbookWithoutNewRecords()
    {
        using var temp=new Scratch();string path=DailyInspectionReportTests.Workbook(temp);
        await using(var report=new DailyInspectionReport(_=>{}))
        {
            report.Record(DailyInspectionReportTests.Result(temp));report.Record(DailyInspectionReportTests.Result(temp,"two"));await report.FlushAsync();
        }
        Edit(path,document=>
        {
            document.Descendants(Ns+"row").ElementAt(1).Remove();Cell(document,"P3").ReplaceWith(TextCell("P3","人工修改编号"));
        });
        byte[] manual=File.ReadAllBytes(path);
        await using(var report=new DailyInspectionReport(_=>{}))
        {
            report.Recover(temp.Path);await report.FlushAsync();Assert.Equal(manual,File.ReadAllBytes(path));
            report.Record(DailyInspectionReportTests.Result(temp,"three"));await report.FlushAsync();
        }
        var rows=DailyInspectionReportTests.Cells(path);Assert.Equal(3,rows.Count);
        Assert.Equal("人工修改编号",rows[1]["P"]);Assert.Equal("three",rows[2]["P"]);
    }

    [Fact] public async Task LegacyModelHeadersStillMapAfterColumnsAreReordered()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();
        await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(DailyInspectionReportTests.Result(temp));await report.FlushAsync();
        string path=DailyInspectionReportTests.Workbook(temp);
        Edit(path,document=>
        {
            Cell(document,"H1").ReplaceWith(TextCell("R1","异常指数模型判定（SVM六段）"));
            Cell(document,"H2").SetAttributeValue("r","R2");
            Cell(document,"J1").ReplaceWith(TextCell("S1","突变异音模型判定（DETR）"));
            Cell(document,"J2").SetAttributeValue("r","S2");
        });
        report.Record(DailyInspectionReportTests.Result(temp,"two"));await report.FlushAsync();
        for(int attempt=0;attempt<3&&DailyInspectionReportTests.Cells(path).Count<3;attempt++)
        {
            await Task.Delay(50);
            await report.FlushAsync();
        }
        var rows=DailyInspectionReportTests.Cells(path);
        Assert.Equal(3,rows.Count);
        Assert.Equal(rows[1]["R"],rows[2]["R"]);
        Assert.Equal(rows[1]["S"],rows[2]["S"]);
        Assert.False(rows[2].ContainsKey("H"));
        Assert.False(rows[2].ContainsKey("J"));
    }

    [Fact] public async Task SharedStringsAndReorderedKnownColumnsAcceptNewRows()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(DailyInspectionReportTests.Result(temp));await report.FlushAsync();string path=DailyInspectionReportTests.Workbook(temp);
        Edit(path,document=>
        {
            Cell(document,"B1").SetAttributeValue("r","R1");Cell(document,"B2").SetAttributeValue("r","R2");
            var header=Cell(document,"R1");header.RemoveNodes();header.SetAttributeValue("t","s");header.Add(new XElement(Ns+"v","0"));
        });
        using(var zip=ZipFile.Open(path,ZipArchiveMode.Update))
        {using var writer=new StreamWriter(zip.CreateEntry("xl/sharedStrings.xml").Open());writer.Write($"<sst xmlns=\"{Ns}\"><si><t>原始标签</t></si></sst>");}
        report.Record(DailyInspectionReportTests.Result(temp,"two"));await report.FlushAsync();
        var rows=DailyInspectionReportTests.Cells(path);Assert.Equal("OK",rows[2]["R"]);Assert.False(rows[2].ContainsKey("B"));Assert.Empty(errors);
    }

    [Fact] public async Task LegacyWorkbookWithoutExportLedgerKeepsManualChangesAndDeduplicates()
    {
        using var temp=new Scratch();string path=DailyInspectionReportTests.Workbook(temp);
        await using(var report=new DailyInspectionReport(_=>{})){report.Record(DailyInspectionReportTests.Result(temp));await report.FlushAsync();}
        File.Delete(Path.Combine(temp.Path,"logs","20261102","判断记录.jsonl.excel-export.json"));
        Edit(path,document=>Cell(document,"B2").ReplaceWith(TextCell("B2","复判")));
        await using(var report=new DailyInspectionReport(_=>{})){report.Recover(temp.Path);report.Record(DailyInspectionReportTests.Result(temp,"two"));await report.FlushAsync();}
        var rows=DailyInspectionReportTests.Cells(path);Assert.Equal(3,rows.Count);Assert.Equal("复判",rows[1]["B"]);
    }

    [Fact] public async Task ExcelTableRangesExpandAndAdditionalWorksheetRemainsIntact()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(DailyInspectionReportTests.Result(temp));await report.FlushAsync();string path=DailyInspectionReportTests.Workbook(temp);
        XNamespace rel="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace pkg="http://schemas.openxmlformats.org/package/2006/relationships";
        string notes=$"<worksheet xmlns=\"{Ns}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>人工复判说明</t></is></c></row></sheetData></worksheet>";
        Edit(path,d=>d.Root!.Add(new XElement(Ns+"tableParts",new XAttribute("count",1),new XElement(Ns+"tablePart",new XAttribute(rel+"id","tableRelation")))));
        using(var zip=ZipFile.Open(path,ZipArchiveMode.Update))
        {
            EditPart(zip,"xl/workbook.xml",d=>d.Root!.Element(Ns+"sheets")!.Add(new XElement(Ns+"sheet",new XAttribute("name","复判说明"),new XAttribute("sheetId",2),new XAttribute(rel+"id","notesRelation"))));
            EditPart(zip,"xl/_rels/workbook.xml.rels",d=>d.Root!.Add(new XElement(pkg+"Relationship",new XAttribute("Id","notesRelation"),new XAttribute("Type",rel.NamespaceName+"/worksheet"),new XAttribute("Target","worksheets/sheet2.xml"))));
            EditPart(zip,"[Content_Types].xml",d=>
            {
                XNamespace ns=d.Root!.Name.Namespace;
                d.Root.Add(new XElement(ns+"Override",new XAttribute("PartName","/xl/worksheets/sheet2.xml"),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));
                d.Root.Add(new XElement(ns+"Override",new XAttribute("PartName","/xl/tables/table1.xml"),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.table+xml")));
            });
            using(var writer=new StreamWriter(zip.CreateEntry("xl/worksheets/sheet2.xml").Open()))writer.Write(notes);
            using(var writer=new StreamWriter(zip.CreateEntry("xl/worksheets/_rels/sheet1.xml.rels").Open()))
                writer.Write($"<Relationships xmlns=\"{pkg}\"><Relationship Id=\"tableRelation\" Type=\"{rel}/table\" Target=\"../tables/table1.xml\"/></Relationships>");
            using(var writer=new StreamWriter(zip.CreateEntry("xl/tables/table1.xml").Open()))
            {
                var columns=Enumerable.Range(1,16).Select(i=>new XElement(Ns+"tableColumn",new XAttribute("id",i),new XAttribute("name","字段"+i)));
                writer.Write(new XElement(Ns+"table",new XAttribute("id",1),new XAttribute("name","InspectionTable"),new XAttribute("displayName","InspectionTable"),new XAttribute("ref","A1:P2"),
                    new XElement(Ns+"autoFilter",new XAttribute("ref","A1:P2")),new XElement(Ns+"tableColumns",new XAttribute("count",16),columns)));
            }
        }
        report.Record(DailyInspectionReportTests.Result(temp,"two"));await report.FlushAsync();Assert.Empty(errors);
        using var saved=ZipFile.OpenRead(path);using var noteStream=new StreamReader(saved.GetEntry("xl/worksheets/sheet2.xml")!.Open());
        Assert.Equal(notes,noteStream.ReadToEnd());using var tableStream=saved.GetEntry("xl/tables/table1.xml")!.Open();var table=XDocument.Load(tableStream);
        Assert.Equal("A1:P3",(string?)table.Root!.Attribute("ref"));Assert.Equal("A1:P3",(string?)table.Root.Element(Ns+"autoFilter")!.Attribute("ref"));
        Assert.Equal(3,DailyInspectionReportTests.Cells(path).Count);
    }

    [Fact] public async Task EditsMadeWhileExcelIsLockedSurviveRetryAndCorruptWorkbookIsNotRebuilt()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(DailyInspectionReportTests.Result(temp));await report.FlushAsync();string path=DailyInspectionReportTests.Workbook(temp);
        using(var locked=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {report.Record(DailyInspectionReportTests.Result(temp,"two"));await report.FlushAsync();}
        Edit(path,document=>Cell(document,"B2").ReplaceWith(TextCell("B2","占用期间修改")));
        await report.FlushAsync();Assert.Equal("占用期间修改",DailyInspectionReportTests.Cells(path)[1]["B"]);
        byte[] valid=File.ReadAllBytes(path);File.WriteAllText(path,"damaged workbook");
        report.Record(DailyInspectionReportTests.Result(temp,"three"));await report.FlushAsync();
        Assert.Equal("damaged workbook",File.ReadAllText(path));
        File.WriteAllBytes(path,valid);await report.FlushAsync();Assert.Equal(4,DailyInspectionReportTests.Cells(path).Count);
        Assert.Contains(errors,message=>message.Contains("每日推理结果Excel更新失败"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!,"*.tmp"));
    }
}
