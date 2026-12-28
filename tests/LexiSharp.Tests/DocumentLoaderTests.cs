using LexiSharp.Core;
using LexiSharp.OfficeIMO;
using OfficeIMO.Excel;
using OfficeIMO.Pdf;
using OfficeIMO.PowerPoint;
using OfficeIMO.Word;
using Xunit;

namespace LexiSharp.Tests;

public sealed class DocumentLoaderTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = Directory.CreateTempSubdirectory("lexisharp-documents-").FullName;
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private static void WriteWord(string path, string needle)
    {
        using var document = WordDocument.Create(path);
        document.AddHeading("Report Title", 1);
        document.AddParagraph(needle);
        document.Save();
    }

    private static void WriteExcel(string path, string sheet, string needle)
    {
        using var document = ExcelDocument.Create(path);
        ExcelSheet worksheet = document.AddSheet(sheet);
        worksheet.SetValues(new (int, int, object)[]
        {
            (1, 1, "Item"), (1, 2, "Amount"),
            (2, 1, needle), (2, 2, "42"),
        });
        document.Save();
    }

    private static void WritePowerPoint(string path, string needle)
    {
        using var document = PowerPointDocument.Create(path);
        var slide = document.AddSlide();
        slide.AddTextBox("Deck Title");
        slide.AddTextBox(needle);
        document.Save();
    }

    private static void WritePdf(string path, string needle)
    {
        using var document = PdfDocument.Create(path);
        document.AddHeading("PDF Title", 1);
        document.AddParagraph(needle);
        document.Save();
    }

    [Fact]
    public void LoadDirectory_ExtractsOfficePdfEmailHtmlAndCsvWithProvenanceFields()
    {
        using var dir = new TempDir();

        WriteWord(System.IO.Path.Combine(dir.Path, "report.docx"), "WordNeedle");
        WriteExcel(System.IO.Path.Combine(dir.Path, "budget.xlsx"), "BudgetSheet", "SpreadsheetNeedle");
        WritePowerPoint(System.IO.Path.Combine(dir.Path, "deck.pptx"), "SlidesNeedle");
        WritePdf(System.IO.Path.Combine(dir.Path, "manual.pdf"), "PdfNeedle");
        File.WriteAllText(
            System.IO.Path.Combine(dir.Path, "mail.eml"),
            "From: a@example.com\r\nTo: b@example.com\r\nSubject: Email Subject\r\n\r\nEmailBodyNeedle");
        File.WriteAllText(
            System.IO.Path.Combine(dir.Path, "page.html"),
            "<html><body><h1>Html Title</h1><p>HtmlNeedle</p></body></html>");
        File.WriteAllText(
            System.IO.Path.Combine(dir.Path, "rows.csv"),
            "name,amount\nWidget,CsvNeedle\n");

        DocumentLoadResult loaded = DocumentLoader.LoadDirectory(dir.Path);

        Assert.Empty(loaded.Failures);
        Assert.Contains(loaded.Documents, d => d.Text.Contains("WordNeedle", StringComparison.Ordinal));
        Assert.Contains(loaded.Documents, d => d.Text.Contains("SpreadsheetNeedle", StringComparison.Ordinal));
        Assert.Contains(loaded.Documents, d => d.Text.Contains("SlidesNeedle", StringComparison.Ordinal));
        Assert.Contains(loaded.Documents, d => d.Text.Contains("PdfNeedle", StringComparison.Ordinal));
        Assert.Contains(loaded.Documents, d => d.Text.Contains("EmailBodyNeedle", StringComparison.Ordinal));
        Assert.Contains(loaded.Documents, d => d.Text.Contains("HtmlNeedle", StringComparison.Ordinal));
        Assert.Contains(loaded.Documents, d => d.Text.Contains("CsvNeedle", StringComparison.Ordinal));

        SearchDocument word = loaded.Documents.First(d => d.Text.Contains("WordNeedle", StringComparison.Ordinal));
        Assert.StartsWith("report.docx#", word.Id, StringComparison.Ordinal);
        Assert.Equal("report.docx", word.Fields!["path"]);
        Assert.Equal("report.docx", word.Fields["source"]);
        Assert.Equal("docx", word.Fields["format"]);
        Assert.True(int.TryParse(word.Fields["chunk_index"], out int wordIndex) && wordIndex >= 0);
        Assert.True(int.TryParse(word.Fields["chunk_start"], out int wordStart) && wordStart >= 0);
        Assert.Equal(word.Text.Length.ToString(), word.Fields["chunk_length"]);
        Assert.Contains("Report Title", word.Fields["heading"], StringComparison.Ordinal);

        SearchDocument excel = loaded.Documents.First(d => d.Text.Contains("SpreadsheetNeedle", StringComparison.Ordinal));
        Assert.Equal("BudgetSheet", excel.Fields!["sheet"]);
        Assert.Equal("A1:B2", excel.Fields["range"]);

        SearchDocument slides = loaded.Documents.First(d => d.Text.Contains("SlidesNeedle", StringComparison.Ordinal));
        Assert.Equal("1", slides.Fields!["slide"]);

        SearchDocument pdf = loaded.Documents.First(d => d.Text.Contains("PdfNeedle", StringComparison.Ordinal));
        Assert.Equal("1", pdf.Fields!["page"]);

        // The chunk spans tile the concatenated document text without gaps or overlaps.
        foreach (IGrouping<string, SearchDocument> group in loaded.Documents.GroupBy(d => d.Fields!["path"]))
        {
            var chunks = group.OrderBy(d => int.Parse(d.Fields!["chunk_index"])).ToList();
            int expectedStart = 0;

            foreach (SearchDocument chunk in chunks)
            {
                Assert.Equal(expectedStart, int.Parse(chunk.Fields!["chunk_start"]));
                Assert.Equal(chunk.Text.Length, int.Parse(chunk.Fields!["chunk_length"]));
                expectedStart += chunk.Text.Length;
            }
        }
    }

    [Fact]
    public void LoadDirectory_SkipsExcludedHiddenAndUnsupportedFilesAndReportsFailures()
    {
        using var dir = new TempDir();
        WriteWord(System.IO.Path.Combine(dir.Path, "keep.docx"), "KeepNeedle");

        string broken = System.IO.Path.Combine(dir.Path, "broken.pdf");
        File.WriteAllText(broken, "not a pdf at all");

        Directory.CreateDirectory(System.IO.Path.Combine(dir.Path, "bin"));
        WriteWord(System.IO.Path.Combine(dir.Path, "bin", "excluded.docx"), "ExcludedNeedle");
        Directory.CreateDirectory(System.IO.Path.Combine(dir.Path, ".hidden"));
        WriteWord(System.IO.Path.Combine(dir.Path, ".hidden", "hidden.docx"), "HiddenNeedle");
        File.WriteAllText(System.IO.Path.Combine(dir.Path, "note.txt"), "Text file is owned by TextFileLoader.");
        File.WriteAllText(System.IO.Path.Combine(dir.Path, "notes.md"), "# Markdown is owned by MarkdownLoader");

        DocumentLoadResult loaded = DocumentLoader.LoadDirectory(
            dir.Path,
            new DocumentLoadOptions { ExcludedDirectories = new[] { "bin" } });

        Assert.Contains(loaded.Documents, d => d.Text.Contains("KeepNeedle", StringComparison.Ordinal));
        Assert.DoesNotContain(loaded.Documents, d => d.Text.Contains("ExcludedNeedle", StringComparison.Ordinal));
        Assert.DoesNotContain(loaded.Documents, d => d.Text.Contains("HiddenNeedle", StringComparison.Ordinal));
        Assert.DoesNotContain(loaded.Documents, d => d.Fields!["path"].EndsWith(".txt", StringComparison.Ordinal));
        Assert.DoesNotContain(loaded.Documents, d => d.Fields!["path"].EndsWith(".md", StringComparison.Ordinal));

        DocumentReadFailure failure = Assert.Single(loaded.Failures, f => f.Path == "broken.pdf");
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
    }

    [Fact]
    public void LoadFile_UsesSuppliedIdAndHonoursExtensionOptions()
    {
        using var dir = new TempDir();
        string path = System.IO.Path.Combine(dir.Path, "report.docx");
        WriteWord(path, "SingleNeedle");

        IReadOnlyList<SearchDocument> chunks = DocumentLoader.LoadFile(path, id: "custom/report");

        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk => Assert.StartsWith("custom/report#", chunk.Id, StringComparison.Ordinal));
        Assert.All(chunks, chunk => Assert.Equal("custom/report", chunk.Fields!["path"]));

        DocumentLoadResult filtered = DocumentLoader.LoadDirectory(
            dir.Path,
            new DocumentLoadOptions { Extensions = new[] { ".pdf" } });
        Assert.Empty(filtered.Documents);
    }

    [Fact]
    public void DefaultExtensions_CoverCommonDocumentsAndAvoidTextCodeAndInstallers()
    {
        Assert.Contains(".pdf", DocumentLoader.DefaultExtensions);
        Assert.Contains(".docx", DocumentLoader.DefaultExtensions);
        Assert.Contains(".xlsx", DocumentLoader.DefaultExtensions);
        Assert.Contains(".pptx", DocumentLoader.DefaultExtensions);
        Assert.Contains(".eml", DocumentLoader.DefaultExtensions);
        Assert.Contains(".epub", DocumentLoader.DefaultExtensions);

        Assert.DoesNotContain(".txt", DocumentLoader.DefaultExtensions);
        Assert.DoesNotContain(".md", DocumentLoader.DefaultExtensions);
        Assert.DoesNotContain(".cs", DocumentLoader.DefaultExtensions);
        Assert.DoesNotContain(".mp3", DocumentLoader.DefaultExtensions);
        Assert.DoesNotContain(".zip", DocumentLoader.DefaultExtensions);
    }

    [Fact]
    public void LoadDirectory_ComparesExtensionCaseInsensitively()
    {
        using var dir = new TempDir();
        WriteWord(System.IO.Path.Combine(dir.Path, "REPORT.DOCX"), "UpperCaseNeedle");

        DocumentLoadResult loaded = DocumentLoader.LoadDirectory(dir.Path);

        Assert.Empty(loaded.Failures);
        Assert.Contains(loaded.Documents, d => d.Text.Contains("UpperCaseNeedle", StringComparison.Ordinal));
    }
}
