#nullable enable

using EasyCon.Core.Capabilities;
using EasyScript;
using Python.Runtime;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EasyCon.Python;

internal enum PythonCustomBinder
{
    None,
    AudioMethod,
    OcrInit,
    OcrRecognize,
    PadClickButtons,
    PadPressButtons,
    PadReleaseButtons,
    PadClickStick,
    PadSetStick,
}

internal sealed record PythonParamModel(
    string Name,
    string PythonType,
    string? DefaultLiteral,
    int ClrIndex,
    Type ClrType);

internal sealed record PythonMemberModel(
    string Kind,
    string Name,
    string? ClrMethodName,
    string Summary,
    string ReturnType,
    IReadOnlyList<PythonParamModel> Params,
    IReadOnlyList<ParameterInfo> AllClrParams,
    MethodInfo? Method,
    PythonCustomBinder CustomBinder = PythonCustomBinder.None);

internal sealed record PythonConstantModel(string Name, long Value);

internal sealed record PythonPortModel(
    string Port,
    Type? ContractType,
    IReadOnlyList<PythonMemberModel> Members,
    IReadOnlyList<PythonConstantModel>? Constants = null);

internal sealed class PythonDescriptorDocument
{
    [JsonPropertyName("port")] public string Port { get; set; } = "";
    [JsonPropertyName("available")] public bool Available { get; set; }
    [JsonPropertyName("constants")] public List<PythonDescriptorConstant> Constants { get; set; } = new();
    [JsonPropertyName("members")] public List<PythonDescriptorMember> Members { get; set; } = new();
}

internal sealed class PythonDescriptorConstant
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("value")] public long Value { get; set; }
}

internal sealed class PythonDescriptorMember
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "method";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("returns")] public string Returns { get; set; } = "None";
    [JsonPropertyName("params")] public List<PythonDescriptorParam> Params { get; set; } = new();
}

internal sealed class PythonDescriptorParam
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "object";
    [JsonPropertyName("default")] public string? DefaultLiteral { get; set; }
}

/// <summary>
/// 能力端口的单一反射事实源：同时驱动 Python 运行期命名空间动态投影、参数转换与 <c>.pyi</c> 存根生成。
/// 新增 <see cref="CapabilitySet"/> 端口时，只需在此登记契约类型。
/// </summary>
internal static class PythonPortCatalog
{
    private static readonly Lazy<IReadOnlyList<PythonPortModel>> LazyModels = new(BuildModels);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IReadOnlyList<PythonPortModel> Models => LazyModels.Value;

    public static string SerializeDescriptor(Func<string, bool> isAvailable)
    {
        var doc = Models.Select(m => new PythonDescriptorDocument
        {
            Port = m.Port,
            Available = isAvailable(m.Port),
            Constants = (m.Constants ?? Array.Empty<PythonConstantModel>())
                .Select(c => new PythonDescriptorConstant { Name = c.Name, Value = c.Value })
                .ToList(),
            Members = m.Members.Select(MakeDescriptorMember).ToList(),
        }).ToList();

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    private static PythonDescriptorMember MakeDescriptorMember(PythonMemberModel m) => new()
    {
        Kind = m.Kind,
        Name = m.Name,
        Summary = m.Summary,
        Returns = m.ReturnType,
        Params = m.Params.Select(p => new PythonDescriptorParam
        {
            Name = p.Name,
            Type = p.PythonType,
            DefaultLiteral = p.DefaultLiteral,
        }).ToList(),
    };

    public static string ToSnakeCase(string pascal)
    {
        return Regex.Replace(pascal, "(?<=[a-z0-9])([A-Z])|(?<=[A-Z])([A-Z][a-z])", "_$1$2")
            .ToLowerInvariant();
    }

    private static IReadOnlyList<PythonPortModel> BuildModels()
    {
        var result = new List<PythonPortModel>();
        AddReflectedPort(result, "pad", typeof(IPadInput), ConfigurePad, PythonPadButtons.Constants);
        AddReflectedPort(result, "capture", typeof(ICaptureSource));
        AddReflectedPort(result, "vision", typeof(IVisionService));
        AddReflectedPort(result, "ocr", typeof(IOcrService), ConfigureOcr);
        AddReflectedPort(result, "inference", typeof(IInference));
        AddAudioPort(result);
        AddReflectedPort(result, "console", typeof(IConsoleIo));
        return result;
    }

    private static void AddReflectedPort(
        List<PythonPortModel> list,
        string portName,
        Type contractType,
        Func<PythonMemberModel, PythonMemberModel>? customize = null,
        IReadOnlyList<PythonConstantModel>? constants = null)
    {
        var members = new List<PythonMemberModel>();
        var methods = contractType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(IDisposable) && m.Name != "Dispose")
            .OrderBy(m => m.Name, StringComparer.Ordinal);

        foreach (MethodInfo method in methods)
        {
            var paramsList = new List<PythonParamModel>();
            ParameterInfo[] allParams = method.GetParameters();
            for (int i = 0; i < allParams.Length; i++)
            {
                ParameterInfo p = allParams[i];
                if (p.ParameterType == typeof(CancellationToken))
                {
                    continue;
                }

                string? defaultLiteral = p.HasDefaultValue ? ToPythonLiteral(p.DefaultValue) : null;
                paramsList.Add(new PythonParamModel(
                    ToSnakeCase(p.Name ?? $"arg{i}"),
                    MapParameterType(p.ParameterType),
                    defaultLiteral,
                    i,
                    p.ParameterType));
            }

            var model = new PythonMemberModel(
                "method",
                ToSnakeCase(method.Name),
                method.Name,
                SummaryFor(portName, method.Name),
                MapReturnType(method.ReturnType),
                paramsList,
                allParams,
                method);

            if (customize is not null)
            {
                model = customize(model);
            }

            members.Add(model);
        }

        foreach (PropertyInfo property in contractType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.CanRead)
                     .OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            members.Add(new PythonMemberModel(
                "property",
                ToSnakeCase(property.Name),
                property.GetMethod?.Name,
                $"{portName}.{ToSnakeCase(property.Name)} property.",
                MapReturnType(property.PropertyType),
                Array.Empty<PythonParamModel>(),
                Array.Empty<ParameterInfo>(),
                property.GetMethod));
        }

        list.Add(new PythonPortModel(portName, contractType, members, constants));
    }

    private static PythonMemberModel ConfigurePad(PythonMemberModel m)
    {
        return m.ClrMethodName switch
        {
            nameof(IPadInput.ClickButtons) => m with
            {
                Summary = "Press and release pad button(s) for duration milliseconds. Use easycon.pad constants; combine multiple buttons with +.",
                CustomBinder = PythonCustomBinder.PadClickButtons,
            },
            nameof(IPadInput.PressButtons) => m with
            {
                Summary = "Press and hold pad button(s). Use easycon.pad constants; combine multiple buttons with +.",
                CustomBinder = PythonCustomBinder.PadPressButtons,
            },
            nameof(IPadInput.ReleaseButtons) => m with
            {
                Summary = "Release pad button(s) previously pressed with press_buttons. Use easycon.pad constants; combine multiple buttons with +.",
                CustomBinder = PythonCustomBinder.PadReleaseButtons,
            },
            nameof(IPadInput.ClickStick) => m with
            {
                Summary = "Tilt stick (easycon.pad.LS or easycon.pad.RS) to (x, y) for duration milliseconds.",
                CustomBinder = PythonCustomBinder.PadClickStick,
            },
            nameof(IPadInput.SetStick) => m with
            {
                Summary = "Set stick (easycon.pad.LS or easycon.pad.RS) position to (x, y).",
                CustomBinder = PythonCustomBinder.PadSetStick,
            },
            _ => m,
        };
    }

    private static PythonMemberModel ConfigureOcr(PythonMemberModel m)
    {
        if (m.ClrMethodName == nameof(IOcrService.Init))
        {
            return m with
            {
                Summary = "Initialize the OCR engine with a language string or a config dict.",
                Params = new[]
                {
                    new PythonParamModel("config", "str | dict | None", "None", 0, typeof(object)),
                },
                CustomBinder = PythonCustomBinder.OcrInit,
            };
        }

        if (m.ClrMethodName == nameof(IOcrService.Recognize))
        {
            return m with
            {
                Summary = "Recognize text in a Base64 image; optional ROI and language.",
                Params = new[]
                {
                    new PythonParamModel("image", "str", null, 0, typeof(ImageRef)),
                    new PythonParamModel("x", "int", "0", -1, typeof(int)),
                    new PythonParamModel("y", "int", "0", -1, typeof(int)),
                    new PythonParamModel("width", "int", "0", -1, typeof(int)),
                    new PythonParamModel("height", "int", "0", -1, typeof(int)),
                    new PythonParamModel("lang", "str | None", "None", -1, typeof(string)),
                },
                CustomBinder = PythonCustomBinder.OcrRecognize,
            };
        }

        return m;
    }

    private static void AddAudioPort(List<PythonPortModel> list)
    {
        MethodInfo[] audioMethods = typeof(IAudioSession).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => !m.IsSpecialName && m.Name != "Dispose")
            .ToArray();

        var members = new List<PythonMemberModel>();
        foreach (MethodInfo method in audioMethods)
        {
            ParameterInfo[] all = method.GetParameters();
            var ps = new List<PythonParamModel>();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].ParameterType == typeof(CancellationToken))
                {
                    continue;
                }

                ps.Add(new PythonParamModel(
                    ToSnakeCase(all[i].Name ?? $"arg{i}"),
                    MapParameterType(all[i].ParameterType),
                    all[i].HasDefaultValue ? ToPythonLiteral(all[i].DefaultValue) : null,
                    i,
                    all[i].ParameterType));
            }

            members.Add(new PythonMemberModel(
                "method",
                ToSnakeCase(method.Name),
                method.Name,
                SummaryFor("audio", method.Name),
                MapReturnType(method.ReturnType),
                ps,
                all,
                method,
                PythonCustomBinder.AudioMethod));
        }

        list.Add(new PythonPortModel("audio", typeof(IAudioService), members));
    }

    private static string SummaryFor(string port, string method) => (port, method) switch
    {
        ("capture", "capture_frame") => "Capture an ROI frame as Base64 PNG (x=-1,y=-1,w=-1,h=-1 for full frame).",
        ("capture", "capture_full_frame") => "Capture a full frame as Base64 PNG, or None when no capture is available.",
        ("ocr", "recognize") => "Recognize text in a Base64 image; optional ROI and language.",
        _ => $"Invoke {port}.{method}.",
    };

    public static string MapParameterType(Type t)
    {
        if (t == typeof(string)) return "str";
        if (t == typeof(bool)) return "bool";
        if (t == typeof(byte) || t == typeof(int) || t == typeof(long) || t == typeof(uint)) return "int";
        if (t == typeof(float) || t == typeof(double)) return "float";
        if (t == typeof(GamePadKey)) return "int";
        if (t == typeof(ImageRef)) return "str";
        if (t == typeof(int[])) return "list[int]";
        if (t == typeof(float[])) return "list[float]";
        if (t == typeof(string[])) return "list[str]";
        if (t == typeof(object)) return "str | dict | None";
        return "object";
    }

    private static string MapReturnType(Type t)
    {
        string baseName = MapParameterType(t);
        bool nullable = !t.IsValueType || Nullable.GetUnderlyingType(t) != null;
        if (t == typeof(void)) return "None";
        if (nullable && baseName != "object" && !baseName.Contains("None", StringComparison.Ordinal))
        {
            return baseName + " | None";
        }

        return baseName;
    }

    public static string? ToPythonLiteral(object? value)
    {
        if (value is null || value is DBNull) return "None";
        if (value is bool b) return b ? "True" : "False";
        if (value is string s) return $"\"{s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        if (value is char c) return $"'{c}'";
        if (value is Enum e) return Convert.ToInt64(e).ToString();
        return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string SerializeMemberForStub(PythonMemberModel m, string indent)
    {
        if (m.Kind == "property")
        {
            return $"{indent}@property\n{indent}def {m.Name}(self) -> {m.ReturnType}: ...\n";
        }

        string sig = m.Params.Count == 0 ? "self" : "self, " + BuildParams(m.Params);
        return $"{indent}def {m.Name}({sig}) -> {m.ReturnType}: ...\n";
    }

    public static string BuildParams(IReadOnlyList<PythonParamModel> ps)
    {
        var parts = new List<string>();
        bool seenDefault = false;
        foreach (PythonParamModel p in ps)
        {
            string literal = p.DefaultLiteral ?? "None";
            string text = $"{p.Name}: {p.PythonType}";
            if (p.DefaultLiteral is not null)
            {
                text += $" = {literal}";
                seenDefault = true;
            }
            else if (seenDefault)
            {
                text += " = None";
            }

            parts.Add(text);
        }

        return string.Join(", ", parts);
    }

    /// <summary>把 Python 实参转换为 C# 参数值。</summary>
    public static object? ConvertArgument(PyObject value, Type targetType)
    {
        try
        {
            if (targetType == typeof(string)) return value.As<string>();
            if (targetType == typeof(bool)) return value.As<bool>();
            if (targetType == typeof(byte))
            {
                long n = value.As<long>();
                if (n < 0 || n > 255) throw new PythonBridgeArgumentException($"byte 参数必须在 0..255 之间，收到 {n}");
                return (byte)n;
            }

            if (targetType == typeof(int))
            {
                long n = value.As<long>();
                if (n < int.MinValue || n > int.MaxValue) throw new PythonBridgeArgumentException($"int 参数超出范围：{n}");
                return (int)n;
            }

            if (targetType == typeof(long)) return value.As<long>();
            if (targetType == typeof(uint))
            {
                long n = value.As<long>();
                if (n < 0 || n > uint.MaxValue) throw new PythonBridgeArgumentException("uint 参数必须在 0..uint.MaxValue 之间");
                return (uint)n;
            }

            if (targetType == typeof(float)) return (float)value.As<double>();
            if (targetType == typeof(double)) return value.As<double>();
            if (targetType == typeof(ImageRef)) return ImageRef.FromBase64(value.As<string>() ?? "");

            if (targetType == typeof(GamePadKey))
            {
                return PythonPadButtons.DecodeSingle(ReadPadMask(value));
            }

            if (targetType == typeof(int[]) || targetType == typeof(float[]))
            {
                if (GetTypeName(value) == "NoneType")
                {
                    return null;
                }

                var numbers = new List<double>();
                foreach (PyObject item in Materialize(value))
                {
                    using (item)
                    {
                        numbers.Add(item.As<double>());
                    }
                }

                return targetType == typeof(int[])
                    ? numbers.Select(n => (int)n).ToArray()
                    : numbers.Select(n => (float)n).ToArray();
            }

            return value.AsManagedObject(targetType);
        }
        catch (Exception ex) when (ex is not PythonBridgeArgumentException && ex is not OperationCanceledException)
        {
            throw new PythonBridgeArgumentException($"参数类型不匹配（期望 {targetType.Name}）：{FirstLine(ex.Message)}", ex);
        }
    }

    public static long ReadPadMask(PyObject value)
    {
        string kind = GetTypeName(value);
        if (kind == "str")
        {
            throw new PythonBridgeArgumentException(
                "按键参数不再接受字符串，请使用 easycon.pad 常量（如 easycon.pad.A + easycon.pad.B）");
        }

        if (kind != "int")
        {
            throw new PythonBridgeArgumentException($"按键参数必须是 easycon.pad 整数常量，收到 {kind}");
        }

        try
        {
            return value.As<long>();
        }
        catch (Exception ex) when (ex is not PythonBridgeArgumentException)
        {
            throw new PythonBridgeArgumentException("按键参数超出整数范围", ex);
        }
    }

    public static List<PyObject> Materialize(PyObject iterable)
    {
        using PyObject builtins = Py.Import("builtins");
        using PyObject listFn = builtins.GetAttr("list");
        using PyObject pyList = listFn.Invoke(new PyObject[] { iterable });
        using PyObject lenFn = builtins.GetAttr("len");
        using PyObject lenObj = lenFn.Invoke(new PyObject[] { pyList });
        long count = lenObj.As<long>();
        var items = new List<PyObject>((int)count);
        for (long i = 0; i < count; i++)
        {
            items.Add(pyList.GetItem((int)i));
        }

        return items;
    }

    public static string GetTypeName(PyObject value)
    {
        using PyObject cls = value.GetAttr("__class__");
        using PyObject name = cls.GetAttr("__name__");
        return name.As<string>();
    }

    public static string FirstLine(string s)
    {
        string first = s.Split('\n')[0].TrimEnd('\r').Trim();
        return first.Length > 0 ? first : s.Trim();
    }
}