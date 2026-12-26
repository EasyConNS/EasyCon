using EasyCon.Script.Bytecode;
using EasyCon.Tests.Support;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace EasyCon.Tests.Bytecode;

/// <summary>
/// docs/VM2.md ↔ 代码 同步锁定。文档曾在六处与实现漂移（容器头字段、Call/CallN 无接收槽哨兵、
/// 带字指令拆分、错误码全集、宿主数据通道、帧容量与行数），且没有任何机制阻止它再次漂移。
/// 本测试把文档里机器可读的部分（§3.2 指令表、§5 头部偏移块、§6.3 特征位表、§7.3 syscall 表）
/// 与代码逐项对拍，并把 ECX1 头部字节布局钉成黄金断言——任一侧改动而另一侧未跟进即红。
/// </summary>
[TestFixture]
public class Vm2DocSyncTests
{
    // ---------- 仓库 / 文档 / 头文件定位 ----------

    static string RepoRoot()
    {
        DirectoryInfo dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EasyCon2.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "从测试输出目录向上找不到 EasyCon2.slnx");
        return dir!.FullName;
    }

    static string DocText()
        => File.ReadAllText(Path.Combine(RepoRoot(), "docs", "VM2.md"));

    static string HeaderText()
    {
        string nativeDir = CvmRunner.FindNativeDir();
        Assert.That(nativeDir, Is.Not.Null, "未找到 src/EasyCon.Vm/native（仓库布局变更？）");
        return File.ReadAllText(Path.Combine(nativeDir!, "ecs_vm.h"));
    }

    static string DocSection(string doc, string startHeading, string endHeading)
    {
        int start = doc.IndexOf(startHeading, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"docs/VM2.md 未找到小节标题 {startHeading}");
        int end = doc.IndexOf(endHeading, start + startHeading.Length, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThan(start), $"docs/VM2.md 未找到小节标题 {endHeading}");
        return doc[start..end];
    }

    // ---------- markdown 表格 / 头文件解析 ----------

    /// <summary>取小节内的 markdown 表格行（跳过分隔行），每行按单元格切分并去空白。</summary>
    static List<string[]> TableRows(string section)
    {
        List<string[]> rows = new List<string[]>();
        foreach (string raw in section.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length < 2 || line[0] != '|' || line[^1] != '|')
                continue;
            string[] cells = line[1..^1].Split('|').Select(cell => cell.Trim()).ToArray();
            bool separator = cells.Length > 0
                && cells.All(cell => cell.Length > 0 && cell.All(ch => ch == '-' || ch == ':'));
            if (separator)
                continue;
            rows.Add(cells);
        }
        return rows;
    }

    static string FirstEnumBody(string header, string startMarker)
    {
        int start = header.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"ecs_vm.h 未找到标记 {startMarker}");
        int open = header.IndexOf("enum {", start, StringComparison.Ordinal);
        Assert.That(open, Is.GreaterThanOrEqualTo(0), $"{startMarker} 之后未找到 enum");
        int close = header.IndexOf("};", open, StringComparison.Ordinal);
        Assert.That(close, Is.GreaterThan(open), "enum 未闭合");
        return header[open..close];
    }

    static string StripLineComments(string text)
        => Regex.Replace(text, @"//[^\n]*", string.Empty);

    static uint ParseUInt(string text)
    {
        string trimmed = text.Trim().TrimEnd('u', 'U');
        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.Parse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : uint.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    /// <summary>名字归一（去下划线 + 大写）：FWrite ↔ FWRITE、OcrConf ↔ OCR_CONF。</summary>
    static string Normalize(string name)
        => name.Replace("_", string.Empty).ToUpperInvariant();

    static uint Crc32Ieee(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    static byte[] WithCrcFieldCleared(byte[] bytes)
    {
        byte[] copy = (byte[])bytes.Clone();
        Array.Clear(copy, 32, 4);
        return copy;
    }

    // ---------- 镜像夹具 ----------

    static EcxImage MinimalImage()
    {
        EcxImage image = new EcxImage
        {
            Entry = 0,
            KeyAction = true,
            NeedIL = false,
            Features = EcsImageFeatures.Capture | EcsImageFeatures.File,
            Modules = new List<string> { "main" },
        };
        image.Consts.Add(EcsConst.FromInt(7));
        image.Functions.Add(new EcsFunction
        {
            Name = "main",
            Module = "main",
            NSlots = 2,
            Instructions = new List<EcsInstruction> { new EcsInstruction(EcsOpcode.Halt, 0, 0) },
        });
        return image;
    }

    /// <summary>三个静态极值互不相同（5 / 4 / 9），用于钉住头部 24..31 的字段位置。</summary>
    static EcxImage ExtremesImage()
    {
        EcxImage image = new EcxImage
        {
            Entry = 0,
            Features = 0,
            Modules = new List<string> { "main" },
        };
        image.Consts.Add(EcsConst.FromString("hello"));
        image.Structs.Add(new EcsStructLayout
        {
            Name = "S",
            Fields = ImmutableArray.Create(new EcsFieldLayout
            {
                Name = "arr",
                Kind = EcsFieldKind.FixedArray,
                Type = EcsTypeCode.Int,
                ElementType = EcsTypeCode.Int,
                Count = 4,
            }),
            SlotCount = 9,
        });
        image.Functions.Add(new EcsFunction
        {
            Name = "main",
            Module = "main",
            NSlots = 4,
            Instructions = new List<EcsInstruction>
            {
                new EcsInstruction(EcsOpcode.Halt, 0, 0),
                new EcsInstruction(EcsOpcode.NewArrV, 1, 4, 0, (uint)EcsTypeCode.Int),
            },
        });
        return image;
    }

    static int CodeSize(EcxImage image)
    {
        int total = 0;
        foreach (EcsFunction function in image.Functions)
            foreach (EcsInstruction instruction in function.Instructions)
                total += EcsFormat.WordCount(instruction.Op) * 4;
        return total;
    }

    // ---------- a) ECX1 头部黄金断言 ----------

    [Test]
    public void Ecx1Header_GoldenLayout_MatchesWriter()
    {
        EcxImage image = MinimalImage();
        byte[] bytes = EcsContainer.WriteImage(image, stripDebug: true, withCrc: true);

        Assert.That(bytes.Length, Is.GreaterThanOrEqualTo(36), "ECX1 头部为定长 36 字节");
        Assert.That(Encoding.ASCII.GetString(bytes, 0, 4), Is.EqualTo("ECX1"), "magic@0");
        Assert.That(BitConverter.ToUInt32(bytes, 0), Is.EqualTo(0x31584345u), "magic@0 小端 u32");
        Assert.That(BitConverter.ToUInt16(bytes, 4), Is.EqualTo(1), "format@4");
        Assert.That(BitConverter.ToUInt16(bytes, 6), Is.EqualTo((ushort)EcsSyscall.AbiRevision), "abi@6");
        Assert.That(BitConverter.ToUInt16(bytes, 8), Is.EqualTo((ushort)image.Features), "feats@8");
        Assert.That(BitConverter.ToUInt16(bytes, 10), Is.EqualTo((ushort)image.Entry), "entry u16@10");
        Assert.That(bytes[12], Is.EqualTo(0x02), "flags@12：stripDebug → 无 bit0；KeyAction → bit1");
        Assert.That(bytes[13], Is.EqualTo((byte)4), "name_len@13 = 主模块名 UTF-8 字节数");
        Assert.That(BitConverter.ToUInt16(bytes, 14), Is.EqualTo(1), "func_count@14");
        Assert.That(BitConverter.ToUInt32(bytes, 16), Is.EqualTo((uint)CodeSize(image)), "code_size@16");
        Assert.That(BitConverter.ToUInt32(bytes, 20), Is.EqualTo(0u), "dbg_size@20（stripDebug）");
        Assert.That(BitConverter.ToUInt16(bytes, 24), Is.EqualTo(0), "max_literal_string_units@24");
        Assert.That(BitConverter.ToUInt16(bytes, 26), Is.EqualTo(0), "max_literal_array_elems@26");
        Assert.That(BitConverter.ToUInt16(bytes, 28), Is.EqualTo(0), "max_struct_slots@28");
        Assert.That(BitConverter.ToUInt16(bytes, 30), Is.EqualTo(0), "reserved u16@30");
        Assert.That(BitConverter.ToUInt32(bytes, 32), Is.EqualTo(Crc32Ieee(WithCrcFieldCleared(bytes))),
            "crc32@32 = 覆盖整幅镜像（本字段按 0 计）的 IEEE CRC-32");
        Assert.That(Encoding.UTF8.GetString(bytes, 36, 4), Is.EqualTo("main"), "头部之后紧跟镜像名");
    }

    [Test]
    public void Ecx1Header_StaticExtremes_SitAtOffsets24To31()
    {
        EcxImage image = ExtremesImage();
        EcsContainer.StaticExtremes extreme = EcsContainer.ComputeStaticExtremes(image.Functions, image.Consts, image.Structs);
        Assert.That(extreme.MaxLiteralStringUnits, Is.EqualTo(5));
        Assert.That(extreme.MaxLiteralArrayElems, Is.EqualTo(4));
        Assert.That(extreme.MaxStructSlots, Is.EqualTo(9));

        byte[] bytes = EcsContainer.WriteImage(image, stripDebug: true, withCrc: true);
        Assert.That(BitConverter.ToUInt16(bytes, 24), Is.EqualTo(5), "max_literal_string_units@24");
        Assert.That(BitConverter.ToUInt16(bytes, 26), Is.EqualTo(4), "max_literal_array_elems@26");
        Assert.That(BitConverter.ToUInt16(bytes, 28), Is.EqualTo(9), "max_struct_slots@28");
        Assert.That(BitConverter.ToUInt16(bytes, 30), Is.EqualTo(0), "reserved u16@30");

        // 头部没有 max_slots / max_depth 字段：这两个内存值不落盘，产物字节必须完全相同。
        EcxImage scaled = ExtremesImage();
        scaled.MaxSlots = 200;
        scaled.MaxDepth = 64;
        byte[] scaledBytes = EcsContainer.WriteImage(scaled, stripDebug: true, withCrc: true);
        Assert.That(scaledBytes, Is.EqualTo(bytes),
            "ECX1 头部不存在 max_slots / max_depth 字段（字节不得随这两个内存值变化）");
    }

    [Test]
    public void Ecx1Header_Crc_IsVerifiedOnRead()
    {
        byte[] bytes = EcsContainer.WriteImage(MinimalImage(), stripDebug: true, withCrc: true);

        EcxImage read = EcsContainer.ReadImage(bytes);
        Assert.That(read.Entry, Is.EqualTo(0));
        Assert.That(read.Features, Is.EqualTo(EcsImageFeatures.Capture | EcsImageFeatures.File));
        Assert.That(read.KeyAction, Is.True);
        Assert.That(read.NeedIL, Is.False);
        Assert.That(read.Modules, Is.EqualTo(new[] { "main" }));
        Assert.That(read.Functions, Has.Count.EqualTo(1));

        // 保留字段被改写 → 读取期以 CRC 失败拒绝
        byte[] tampered = (byte[])bytes.Clone();
        tampered[30] ^= 0xFF;
        BytecodeException tamperedError = Assert.Throws<BytecodeException>(() => EcsContainer.ReadImage(tampered))!;
        Assert.That(tamperedError.Message, Does.Contain("CRC"), "被改写的镜像必须以 CRC 失败拒绝");

        // 重封后同一镜像可读 → 证明拒绝原因正是 CRC（而非其它校验）
        EcsContainer.ResealCrc32(tampered);
        Assert.That(() => EcsContainer.ReadImage(tampered), Throws.Nothing);

        // withCrc:false 的镜像（crc 字段为 0）同样被拒
        byte[] unsigned = EcsContainer.WriteImage(MinimalImage(), stripDebug: true, withCrc: false);
        Assert.That(BitConverter.ToUInt32(unsigned, 32), Is.EqualTo(0u));
        BytecodeException unsignedError = Assert.Throws<BytecodeException>(() => EcsContainer.ReadImage(unsigned))!;
        Assert.That(unsignedError.Message, Does.Contain("CRC"), "未封 CRC 的镜像必须被读取期拒绝");
    }

    [Test]
    public void HeaderLayoutSection_MatchesGoldenOffsets()
    {
        string section = DocSection(DocText(), "## 5.", "## 6.");

        Dictionary<int, string> documented = new Dictionary<int, string>();
        foreach (Match match in Regex.Matches(section, @"^(\d+)\s+(\S+)", RegexOptions.Multiline))
            documented[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)] = match.Groups[2].Value;

        Dictionary<int, string> expected = new Dictionary<int, string>
        {
            [0] = "magic",
            [4] = "format:u16",
            [6] = "abi:u16",
            [8] = "feats:u16",
            [10] = "entry:u16",
            [12] = "flags:u8",
            [13] = "name_len:u8",
            [14] = "func_count:u16",
            [16] = "code_size:u32",
            [20] = "dbg_size:u32",
            [24] = "max_literal_string_units:u16",
            [26] = "max_literal_array_elems:u16",
            [28] = "max_struct_slots:u16",
            [30] = "reserved:u16",
            [32] = "crc32:u32",
        };

        Assert.That(documented.Keys.Where(offset => offset <= 32).OrderBy(offset => offset).ToList(),
            Is.EqualTo(expected.Keys.OrderBy(offset => offset).ToList()),
            "docs/VM2.md §5 头部偏移块与 ECX1 黄金布局漂移（头部偏移集合不一致）");
        Assert.That(documented.Keys.Where(offset => offset > 32).OrderBy(offset => offset).ToList(),
            Is.EqualTo(new List<int> { 36 }),
            "头部定长 36 字节：其后第一个载荷偏移必须是 36（镜像名）");
        Assert.That(documented[36], Does.StartWith("镜像名"), "偏移 36 应为镜像名");
        foreach (KeyValuePair<int, string> pair in expected)
            Assert.That(documented[pair.Key], Is.EqualTo(pair.Value),
                $"docs/VM2.md §5 偏移 {pair.Key} 的字段名漂移");

        Assert.That(section, Does.Contain("没有 max_slots / max_depth 字段"),
            "docs/VM2.md §5 必须写明头部没有 max_slots / max_depth 字段");
    }

    // ---------- b) 指令表 ↔ EcsFormat ----------

    [Test]
    public void InstructionTable_MatchesEcsFormatRowByRow()
    {
        List<string[]> rows = TableRows(DocSection(DocText(), "### 3.2", "### 3.3"));
        Assert.That(rows, Is.Not.Empty, "docs/VM2.md §3.2 未解析出任何表格行");

        Assert.That(rows[0], Is.EqualTo(new[] { "操作码", "值", "格式", "字数", "结果槽" }),
            "docs/VM2.md §3.2 指令表表头漂移（列序/列名变化需同步本测试）");

        List<EcsOpcode> opcodes = Enum.GetValues<EcsOpcode>().ToList();
        List<string[]> data = rows.Skip(1).ToList();
        Assert.That(data.Count, Is.EqualTo(opcodes.Count),
            $"docs/VM2.md §3.2 指令表行数 {data.Count} 与 EcsOpcode 声明数 {opcodes.Count} 不一致");

        for (int i = 0; i < data.Count; i++)
        {
            string[] cells = data[i];
            if (cells.Length != 5)
                Assert.Fail($"docs/VM2.md §3.2 第 {i + 1} 个数据行无法解析（应为 5 列）：| {string.Join(" | ", cells)} |");
            bool valueParsed = int.TryParse(cells[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value);
            bool wordsParsed = int.TryParse(cells[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int words);
            if (!valueParsed || !wordsParsed)
                Assert.Fail($"docs/VM2.md §3.2 第 {i + 1} 个数据行的值/字数不是整数：| {string.Join(" | ", cells)} |");

            EcsOpcode op = opcodes[i];
            Assert.That(cells[0], Is.EqualTo(op.ToString()), $"§3.2 第 {i + 1} 行操作码名与 EcsOpcode 声明序漂移");
            Assert.That(value, Is.EqualTo((int)op), $"§3.2 {op} 的值漂移");
            Assert.That(cells[2], Is.EqualTo(EcsFormat.Get(op).ToString()), $"§3.2 {op} 的格式漂移");
            Assert.That(words, Is.EqualTo(EcsFormat.WordCount(op)), $"§3.2 {op} 的字数漂移");
            Assert.That(ParseResultSlotCell(cells[4]), Is.EqualTo(EcsFormat.ResultSlot(op)), $"§3.2 {op} 的结果槽漂移");
        }
    }

    static EcsResultSlot ParseResultSlotCell(string cell)
    {
        switch (cell)
        {
            case "A":
                return EcsResultSlot.A;
            case "C":
                return EcsResultSlot.C;
            case "—":
                return EcsResultSlot.None;
            default:
                Assert.Fail($"§3.2 结果槽单元格 '{cell}' 无法解析（只接受 A / C / —）");
                return EcsResultSlot.None;
        }
    }

    [Test]
    public void CallResultSlot_Sentinel255_RoundTripsAndIsDocumented()
    {
        List<EcsInstruction> instructions = new List<EcsInstruction>
        {
            new EcsInstruction(EcsOpcode.CallN, 1, 2, 255, EcsSyscall.CallFlag | 3u),
        };
        byte[] wire = InstructionCodec.Project(instructions);
        Assert.That(wire, Has.Length.EqualTo(8), "CallN 属 Ext（2 字 = 8 字节）");

        List<EcsInstruction> lifted = InstructionCodec.Lift(wire, 0, wire.Length, "probe");
        Assert.That(lifted, Has.Count.EqualTo(1));
        Assert.That(lifted[0].C, Is.EqualTo(255), "C=255 必须无损往返（无接收槽哨兵）");

        string doc = DocText();
        Assert.That(doc, Does.Contain("C=255"), "docs/VM2.md 必须写明 Call/CallN 的 C=255 无接收槽哨兵");
        Assert.That(doc, Does.Contain("哨兵"), "docs/VM2.md 必须把 C=255 称为哨兵值");
    }

    // ---------- c) syscall / 特征位 ----------

    [Test]
    public void SyscallTable_MatchesCSharpHeaderAndDoc()
    {
        string body = StripLineComments(FirstEnumBody(HeaderText(), "平台 syscall 编号"));
        List<string> cNames = new List<string>();
        List<int> cNumbers = new List<int>();
        int next = 1;
        foreach (Match match in Regex.Matches(body, @"ECS_SYSCALL_(\w+)\s*(?:=\s*(\d+))?"))
        {
            int value = match.Groups[2].Success
                ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)
                : next;
            cNames.Add(match.Groups[1].Value);
            cNumbers.Add(value);
            next = value + 1;
        }
        Assert.That(cNames, Is.Not.Empty, "ecs_vm.h 未解析出 ECS_SYSCALL_* 枚举项");
        Assert.That(cNumbers, Is.EqualTo(Enumerable.Range(1, cNames.Count).ToList()),
            "ECS_SYSCALL_* 编号必须从 1 起连续（发布即 ABI：只追加不回收）");

        // C# 侧：Names[0] 为空占位，Names[i] 即编号 i
        Assert.That(EcsSyscall.Names[0], Is.EqualTo(string.Empty));
        List<string> csNames = EcsSyscall.Names.Skip(1).ToList();
        Assert.That(csNames, Is.EqualTo(cNames), "EcsSyscall.Names 与 ecs_vm.h 的 ECS_SYSCALL_* 声明漂移");

        Dictionary<string, int> csNumbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (FieldInfo field in typeof(EcsSyscall).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (!field.IsLiteral || field.FieldType != typeof(int))
                continue;
            if (field.Name == "AbiRevision")
                continue;
            csNumbers[Normalize(field.Name)] = (int)field.GetRawConstantValue()!;
        }
        Assert.That(csNumbers.Count, Is.EqualTo(cNames.Count), "EcsSyscall 编号常量个数与 ecs_vm.h 不一致");
        for (int i = 0; i < cNames.Count; i++)
        {
            Assert.That(csNumbers.ContainsKey(Normalize(cNames[i])), Is.True, $"EcsSyscall 缺少 {cNames[i]} 对应常量");
            Assert.That(csNumbers[Normalize(cNames[i])], Is.EqualTo(cNumbers[i]), $"EcsSyscall 常量与 {cNames[i]} 编号漂移");
        }

        List<string[]> rows = TableRows(DocSection(DocText(), "### 7.3", "### 7.4"));
        Assert.That(rows, Is.Not.Empty, "docs/VM2.md §7.3 未解析出表格行");
        Assert.That(rows[0][0], Is.EqualTo("编号"), "docs/VM2.md §7.3 表头首列应为「编号」");
        List<string[]> data = rows.Skip(1).ToList();
        Assert.That(data.Count, Is.EqualTo(cNames.Count), "docs/VM2.md §7.3 行数与 syscall 数不一致");

        for (int i = 0; i < data.Count; i++)
        {
            string[] cells = data[i];
            int number = 0;
            bool numberParsed = cells.Length >= 2
                && int.TryParse(cells[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
            if (!numberParsed)
                Assert.Fail($"docs/VM2.md §7.3 第 {i + 1} 个数据行无法解析：| {string.Join(" | ", cells)} |");
            Assert.That(number, Is.EqualTo(cNumbers[i]), $"§7.3 第 {i + 1} 行编号与 ecs_vm.h 漂移");
            Assert.That(cells[1], Is.EqualTo(cNames[i]), $"§7.3 第 {i + 1} 行名称与 ecs_vm.h 漂移");
            Assert.That(cells[1], Is.EqualTo(csNames[i]), $"§7.3 第 {i + 1} 行名称与 EcsSyscall.Names 漂移");
        }
    }

    [Test]
    public void ImageFeatures_MatchCSharpHeaderAndDoc()
    {
        string header = HeaderText();
        Dictionary<string, uint> cMacros = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(header, @"#define\s+ECS_FEAT_(\w+)\s+(0x[0-9A-Fa-f]+|\d+)u?"))
            cMacros[match.Groups[1].Value] = ParseUInt(match.Groups[2].Value);
        Assert.That(cMacros, Is.Not.Empty, "ecs_vm.h 未解析出 ECS_FEAT_* 宏");

        Dictionary<string, uint> csFeatures = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (FieldInfo field in typeof(EcsImageFeatures).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.IsLiteral && field.FieldType == typeof(uint))
                csFeatures[field.Name.ToUpperInvariant()] = (uint)field.GetRawConstantValue()!;
        Assert.That(csFeatures, Is.Not.Empty, "EcsImageFeatures 未解析出常量");

        // 显式锁定不对称：C 侧刻意没有 ECS_FEAT_VISION（VISION 只在桌面 C# 能力装配中消费）。
        Assert.That(cMacros.ContainsKey("VISION"), Is.False,
            "ecs_vm.h 出现了 ECS_FEAT_VISION：本测试锁定的不对称需随之更新（并同步 docs/VM2.md §6.3）");
        Assert.That(csFeatures.ContainsKey("VISION"), Is.True, "EcsImageFeatures.Vision 应存在");
        Assert.That(cMacros.Keys.OrderBy(name => name, StringComparer.Ordinal).ToList(),
            Is.EqualTo(csFeatures.Keys.Where(name => name != "VISION").OrderBy(name => name, StringComparer.Ordinal).ToList()),
            "ecs_vm.h 的 ECS_FEAT_* 集合应恰好等于 EcsImageFeatures 去掉 VISION");

        foreach (KeyValuePair<string, uint> pair in csFeatures)
        {
            if (cMacros.TryGetValue(pair.Key, out uint cValue))
                Assert.That(cValue, Is.EqualTo(pair.Value), $"ECS_FEAT_{pair.Key} 与 EcsImageFeatures.{pair.Key} 数值漂移");
            else
                Assert.That(pair.Key, Is.EqualTo("VISION"), $"C 侧缺少 ECS_FEAT_{pair.Key}（除 VISION 外必须双端登记）");
        }

        List<string[]> rows = TableRows(DocSection(DocText(), "### 6.3", "### 6.4"));
        Assert.That(rows, Is.Not.Empty, "docs/VM2.md §6.3 未解析出特征位表");
        List<string[]> data = rows.Skip(1).ToList();
        Assert.That(data.Count, Is.EqualTo(csFeatures.Count), "docs/VM2.md §6.3 特征位行数与 EcsImageFeatures 不一致");

        for (int i = 0; i < data.Count; i++)
        {
            string[] cells = data[i];
            if (cells.Length < 3)
                Assert.Fail($"docs/VM2.md §6.3 第 {i + 1} 个数据行无法解析：| {string.Join(" | ", cells)} |");
            string name = cells[0];
            Assert.That(csFeatures.ContainsKey(name), Is.True, $"§6.3 特征位 {name} 在 EcsImageFeatures 中不存在");
            Assert.That(ParseUInt(cells[1]), Is.EqualTo(csFeatures[name]), $"§6.3 特征位 {name} 的值漂移");
            if (cMacros.ContainsKey(name))
                Assert.That(cells[2], Is.EqualTo("ECS_FEAT_" + name), $"§6.3 特征位 {name} 的 C 侧宏列漂移");
            else
                Assert.That(cells[2], Does.Contain("无对应宏"), $"§6.3 特征位 {name} 在 C 侧无宏，必须显式标注");
        }
    }

    // ---------- d) 无死文档引用 ----------

    [Test]
    public void NoFile_ReferencesDeadDocs()
    {
        string root = RepoRoot();
        string[] deadNames = new[] { "ZeroAllocVm", "SingleStreamFormat" };
        string selfName = "Vm2DocSyncTests.cs";
        List<string> hits = new List<string>();

        foreach (string dirName in new[] { "src", "test", "docs" })
        {
            string dir = Path.Combine(root, dirName);
            Assert.That(Directory.Exists(dir), Is.True, $"仓库缺少 {dirName}/ 目录");
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (relative.Contains("/obj/") || relative.Contains("/bin/") || relative.Contains("/.git/"))
                    continue;
                if (string.Equals(Path.GetFileName(file), selfName, StringComparison.OrdinalIgnoreCase))
                    continue;
                string text;
                try
                {
                    text = File.ReadAllText(file);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (string dead in deadNames)
                    if (text.Contains(dead, StringComparison.Ordinal))
                        hits.Add($"{relative} 仍引用 {dead}");
            }
        }

        Assert.That(hits, Is.Empty,
            "src/、test/、docs/ 下不得再引用不存在的 docs/ZeroAllocVm.md 与 docs/SingleStreamFormat.md：\n"
            + string.Join("\n", hits));
    }
}