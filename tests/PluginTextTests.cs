using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace AgentDeck
{
    static class PluginTextTests
    {
        const string Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        const string Excel = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string Sheet = "xl/worksheets/sheet1.xml";
        const string Document = "word/document.xml";

        static byte[] Zip(params string[] parts)
        {
            using (var output = new MemoryStream())
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    for (int i = 0; i < parts.Length; i += 2)
                        using (var writer = new StreamWriter(zip.CreateEntry(parts[i]).Open(), new UTF8Encoding(false)))
                            writer.Write(parts[i + 1]);
                }
                return output.ToArray();
            }
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void Reject(string name, byte[] bytes)
        {
            try { PluginText.Extract(name, bytes); }
            catch (InvalidOperationException error)
            {
                Assert(error.Message.Contains("人工摘录"), "Missing manual extraction guidance");
                return;
            }
            throw new Exception("Expected rejection for " + name);
        }

        static string Page(string content)
        {
            return "<worksheet xmlns='" + Excel + "'><sheetData><row>" + content + "</row></sheetData></worksheet>";
        }

        static void Main()
        {
            var utf = Encoding.UTF8;
            const string text = "报价,日期\n100.25,明天";
            foreach (var ext in new[] { ".txt", ".MD", ".csv", ".json" })
            {
                Assert(PluginText.Extract("file" + ext, utf.GetBytes(text)) == text, "UTF-8");
                Assert(PluginText.Extract("file" + ext, utf.GetPreamble().Concat(utf.GetBytes(text)).ToArray()) == text, "BOM");
            }
            var longText = new string('字', 6001);
            Assert(PluginText.Extract("long.txt", utf.GetBytes(longText)).Length == 6000, "Text limit");
            Assert(PluginText.Extract("emoji.txt", utf.GetBytes(new string('A', 5999) + "\U0001F60A")).Length == 5999, "Surrogate split");
            Reject("bad.txt", utf.GetBytes(longText).Concat(new byte[] { 0xc0, 0x80 }).ToArray());
            Reject("binary.txt", new byte[] { 1, 0, 2 });
            Reject("utf16.txt", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray());
            Reject("too-big.txt", new byte[16 * 1024 * 1024 + 1]);
            Reject("file.pdf", utf.GetBytes("PDF"));
            Reject("photo.jpg", utf.GetBytes("photo"));
            Reject("file.doc", utf.GetBytes("OLE"));
            Console.WriteLine("PASS UTF-8 / BOM, full input validation, surrogate-safe limit and unsupported formats");

            string doc = "<w:document xmlns:w='" + Word + "'><w:body><w:p><w:r><w:t>客户</w:t><w:tab/><w:t>甲&amp;乙</w:t></w:r></w:p>" +
                "<w:tbl><w:tr><w:tc><w:p><w:r><w:t>行程</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>广州</w:t></w:r></w:p></w:tc></w:tr></w:tbl>" +
                "</w:body></w:document>";
            var word = PluginText.Extract("内容.docx", Zip(Document, doc));
            Assert(word == "客户\t甲&乙\n行程\t广州", "Word paragraphs/table: " + word);
            Assert(PluginText.Extract("long.docx", Zip(Document, doc.Replace("客户", longText))).Length == 6000, "Word limit");

            string strings = "<sst xmlns='" + Excel + "'><si><t>日期</t></si><si><r><t>客</t></r><r><t>户</t></r></si></sst>";
            string cells = "<c t='s'><v>1</v></c><c t='inlineStr'><is><t>深圳</t></is></c><c><f>DANGEROUS()</f><v>99.5</v></c>";
            string sheet = PluginText.Extract("价格.xlsx", Zip("xl/sharedStrings.xml", strings,
                "xl/worksheets/sheet10.xml", Page("<c t='s'><v>0</v></c>"), Sheet, Page(cells)));
            Assert(sheet == "客户\t深圳\t99.5\n日期", "Shared strings / inline / cached values: " + sheet);
            Assert(PluginText.Extract("inline.xlsx", Zip(Sheet, Page("<c t='inlineStr'><is><t>直接文本</t></is></c>"))) == "直接文本", "Inline");
            Assert(PluginText.Extract("sparse.xlsx", Zip(Sheet,
                Page("<c r='A1'><v>1</v></c><c r='C1'><v>3</v></c>"))) == "1\t\t3", "Sparse cells");
            Console.WriteLine("PASS Word paragraphs and tables, Excel sheets, rich and inline strings, cached formula results");

            Reject("bad.docx", utf.GetBytes("no zip"));
            var forged = Zip(Document, doc, "extra.xml", "<empty/>");
            forged[forged.Length - 14] = forged[forged.Length - 12] = 1;
            Reject("entry-count.docx", forged);
            Reject("bad.xlsx", Zip(Sheet, Page("<c r='XFE1'><v>1</v></c>")));
            Reject("bad.docx", Zip(Document, "<broken>"));
            Reject("bad.docx", Zip(Document, doc, Document, doc));
            Reject("missing.docx", Zip("elsewhere.xml", doc));
            Reject("wrong.docx", Zip(Document, doc.Replace(Word, "urn:unexpected")));
            Reject("dtd.docx", Zip(Document, "<!DOCTYPE x [<!ENTITY bad SYSTEM 'file:///not-readable'>]>" + doc.Replace("客户", "&bad;")));
            Reject("dtd.xlsx", Zip(Sheet, "<!DOCTYPE x [<!ENTITY a 'foo'>]>" + Page(cells)));
            Reject("index.xlsx", Zip(Sheet, Page("<c t='s'><v>-1</v></c>")));
            Reject("deep.docx", Zip(Document, doc.Replace("<w:body>", "<w:body>" + String.Concat(Enumerable.Repeat("<w:p>", 65)))
                .Replace("</w:body>", String.Concat(Enumerable.Repeat("</w:p>", 65)) + "</w:body>")));
            Reject("big.docx", Zip(Document, doc.Replace("客户", new string('X', 8 * 1024 * 1024))));
            string large = Page("<c t='inlineStr'><is><t>" + new string('Y', 6 * 1024 * 1024) + "</t></is></c>");
            Reject("many.xlsx", Zip(Sheet, large, "xl/worksheets/sheet2.xml", large));
            Console.WriteLine("PASS invalid archives, duplicate entries, DTD, nesting, shared index and per-part / aggregate size limits");
        }
    }
}
