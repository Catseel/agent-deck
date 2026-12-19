using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace AgentDeck
{
    internal static class PluginText
    {
        const int Limit = 6000, MiB = 1024 * 1024;
        const string Manual = "请人工摘录所需文字。";
        const string Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        const string Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        static readonly Regex Page = new Regex(@"\Axl/worksheets/sheet([1-9][0-9]{0,6})\.xml\z");

        static void Check(bool valid, string why)
        {
            if (!valid) throw new InvalidOperationException(why + "。" + Manual);
        }

        public static string Extract(string name, byte[] content)
        {
            Check(!String.IsNullOrWhiteSpace(name) && content != null && content.Length > 0 &&
                content.Length <= 16 * MiB, "附件为空或超过 16 MB");
            Check(name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, "附件名称无效");
            var ext = Path.GetExtension(name).ToLowerInvariant();
            string text;
            if (ext == ".txt" || ext == ".md" || ext == ".csv" || ext == ".json")
            {
                int offset = content.Length >= 3 && content[0] == 0xef && content[1] == 0xbb && content[2] == 0xbf ? 3 : 0;
                try
                {
                    int count = content.Length - offset;
                    // Validate the entire input even when only a prefix is displayed.
                    Utf8.GetCharCount(content, offset, count);
                    var prefix = new char[Limit];
                    int used, chars;
                    bool complete;
                    Utf8.GetDecoder().Convert(content, offset, count, prefix, 0, Limit, true, out used, out chars, out complete);
                    text = new string(prefix, 0, chars);
                    Check(Array.IndexOf(content, (byte)0) < 0, "附件包含二进制内容");
                }
                catch (DecoderFallbackException) { throw new InvalidOperationException("文本需要严格的 UTF-8 编码，可带 UTF-8 BOM。" + Manual); }
            }
            else
            {
                Check(ext == ".docx" || ext == ".xlsx", "PDF、图片及其他格式暂不支持自动提取");
                try { text = Office(content, ext == ".docx"); }
                catch (InvalidDataException) { throw new InvalidOperationException("Office 文件损坏或压缩格式不受支持。" + Manual); }
                catch (XmlException) { throw new InvalidOperationException("Office XML 无效、过大或包含禁止的 DTD。" + Manual); }
                catch (IOException) { throw new InvalidOperationException("无法安全读取 Office 文件。" + Manual); }
            }
            Check(!String.IsNullOrWhiteSpace(text), "附件没有可提取的文字");
            return text;
        }

        // The archive is never expanded on disk. Bound the central directory before
        // ZipArchive materializes entries, then verify declared and actual part sizes.
        static int EntryCount(byte[] bytes)
        {
            int end = bytes.Length - 22;
            while (end >= 0 && end >= bytes.Length - 65557 &&
                (BitConverter.ToUInt32(bytes, end) != 0x06054b50 || end + 22 + BitConverter.ToUInt16(bytes, end + 20) != bytes.Length))
                --end;
            Check(end >= 0 && end >= bytes.Length - 65557 && BitConverter.ToUInt32(bytes, end + 4) == 0 &&
                BitConverter.ToUInt16(bytes, end + 8) == BitConverter.ToUInt16(bytes, end + 10) &&
                BitConverter.ToUInt16(bytes, end + 10) <= 512 && BitConverter.ToUInt32(bytes, end + 12) <= MiB,
                "Office 压缩目录无效或过大");
            int count = BitConverter.ToUInt16(bytes, end + 10);
            long offset = BitConverter.ToUInt32(bytes, end + 16);
            Check(offset + BitConverter.ToUInt32(bytes, end + 12) == end, "Office 压缩目录偏移无效");
            // Do not trust a forged entry count: each directory header is at least
            // 46 bytes and is followed by its filename, extra data and comment.
            for (int i = 0; i < count; ++i)
            {
                Check(offset + 46 <= end && BitConverter.ToUInt32(bytes, (int)offset) == 0x02014b50,
                    "Office 压缩目录损坏");
                offset += 46 + BitConverter.ToUInt16(bytes, (int)offset + 28) +
                    BitConverter.ToUInt16(bytes, (int)offset + 30) + BitConverter.ToUInt16(bytes, (int)offset + 32);
            }
            Check(offset == end, "Office 压缩目录数量不符");
            return count;
        }

        static string Office(byte[] bytes, bool word)
        {
            int count = EntryCount(bytes);
            var result = new StringBuilder();
            using (var archive = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read))
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long remaining = 48 * MiB;
                Check(archive.Entries.Count == count, "Office 压缩目录不一致");
                foreach (var entry in archive.Entries)
                {
                    Check(entry.Length >= 0 && entry.Length <= remaining && entry.CompressedLength <= bytes.Length &&
                        entry.FullName.Length <= 256 && names.Add(entry.FullName), "Office 解压体积过大或包含重复文件");
                    remaining -= entry.Length;
                }
                var budget = new XmlBudget();
                if (word) budget.Read(archive.GetEntry("word/document.xml"), "document", result);
                else
                {
                    var strings = archive.GetEntry("xl/sharedStrings.xml");
                    if (strings != null) budget.Read(strings, "sst", result);
                    var pages = archive.Entries.Where(e => Page.IsMatch(e.FullName))
                        .OrderBy(e => Int32.Parse(Page.Match(e.FullName).Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
                    Check(pages.Length > 0 && pages.Length <= 64, "工作表缺失或过多");
                    foreach (var page in pages) budget.Read(page, "worksheet", result);
                }
            }
            return result.ToString().TrimEnd();
        }

        static void Append(StringBuilder output, string value)
        {
            int length = Math.Min(Limit - output.Length, value.Length);
            if (length > 0 && Char.IsHighSurrogate(value[length - 1])) --length;
            if (length > 0) output.Append(value, 0, length);
        }

        sealed class XmlBudget
        {
            int remaining = 12 * MiB, nodes = 400000;
            readonly List<string> shared = new List<string>();

            public void Read(ZipArchiveEntry entry, string root, StringBuilder output)
            {
                Check(entry != null && entry.Length > 0 && entry.Length <= 8 * MiB && entry.Length <= remaining,
                    "Office 正文缺失或超过安全读取上限");
                var bytes = new byte[(int)entry.Length];
                remaining -= bytes.Length;
                using (var input = entry.Open())
                {
                    int read, offset = 0;
                    while (offset < bytes.Length && (read = input.Read(bytes, offset, bytes.Length - offset)) > 0) offset += read;
                    Check(offset == bytes.Length && input.ReadByte() == -1, "Office 解压大小不符");
                }
                var options = new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true,
                    MaxCharactersInDocument = 8 * MiB, MaxCharactersFromEntities = 1024
                };
                using (var xml = XmlReader.Create(new MemoryStream(bytes, false), options))
                {
                    xml.MoveToContent();
                    var ns = xml.NamespaceURI;
                    bool word = root == "document";
                    Check(xml.LocalName == root && (ns == (word ? Word : Sheet) ||
                        ns == "http://purl.oclc.org/ooxml/" + (word ? "wordprocessingml/main" : "spreadsheetml/main")),
                        "Office 正文结构不受支持");
                    var item = new StringBuilder();
                    bool inItem = false, inCell = false, firstCell = true, firstParagraph = true;
                    int column = 0;
                    string type = "";
                    while (xml.Read())
                    {
                        Check(--nodes >= 0 && xml.Depth <= 64 && xml.AttributeCount <= 128, "Office XML 结构过于复杂");
                        if (xml.NamespaceURI != ns) continue;
                        var tag = xml.LocalName;
                        bool start = xml.NodeType == XmlNodeType.Element;
                        bool end = xml.NodeType == XmlNodeType.EndElement || (start && xml.IsEmptyElement);
                        if (word)
                        {
                            if (start && tag == "t" && !xml.IsEmptyElement) Append(output, xml.ReadString());
                            else if (start && tag == "tab") Append(output, "\t");
                            else if ((start && (tag == "br" || tag == "cr")) || (end && (tag == "tr" || (tag == "p" && !inCell))))
                                Append(output, "\n");
                            else if (start && tag == "tc")
                            {
                                if (!firstCell) Append(output, "\t");
                                firstCell = false;
                                firstParagraph = true;
                                inCell = !xml.IsEmptyElement;
                            }
                            else if (end && tag == "tc") inCell = false;
                            else if (start && tag == "tr") firstCell = true;
                            else if (start && tag == "p" && inCell)
                            {
                                if (!firstParagraph) Append(output, " ");
                                firstParagraph = false;
                            }
                        }
                        else if (root == "sst")
                        {
                            if (start && tag == "si") { item.Clear(); inItem = true; }
                            if (inItem && start && tag == "t" && !xml.IsEmptyElement) Append(item, xml.ReadString());
                            if (end && tag == "si")
                            {
                                Check(shared.Count < 50000, "共享字符串数量过多");
                                shared.Add(item.ToString());
                                inItem = false;
                            }
                        }
                        else
                        {
                            if (start && tag == "row") column = 0;
                            if (end && tag == "row") Append(output, "\n");
                            if (start && tag == "c")
                            {
                                int next = 0;
                                foreach (var ch in xml.GetAttribute("r") ?? "")
                                {
                                    if (ch < 'A' || ch > 'Z') break;
                                    next = next * 26 + (ch - 'A' + 1);
                                    Check(next <= 16384, "单元格列号无效");
                                }
                                if (next <= column) next = column + 1;
                                int tabs = Math.Min(Limit - output.Length, next - Math.Max(1, column));
                                if (tabs > 0) output.Append('\t', tabs);
                                column = next;
                                type = xml.GetAttribute("t") ?? "";
                                inCell = !xml.IsEmptyElement;
                            }
                            if (end && tag == "c") inCell = false;
                            if (!inCell || !start || xml.IsEmptyElement) continue;
                            // Read cached values and inline text only. Never evaluate formulas or links.
                            if (tag == "t" && type == "inlineStr") Append(output, xml.ReadString());
                            if (tag != "v") continue;
                            var value = xml.ReadString();
                            if (type == "s")
                            {
                                int index;
                                Check(Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
                                    index >= 0 && index < shared.Count, "共享字符串索引无效");
                                value = shared[index];
                            }
                            Append(output, value);
                        }
                    }
                }
            }
        }
    }
}
