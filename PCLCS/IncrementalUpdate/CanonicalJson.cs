#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PCLCS.IncrementalUpdate;

/// <summary>
/// 复刻 Python json.dumps(..., ensure_ascii=False, sort_keys=True) 的默认输出，
/// 用于 Pulses Easier v1/v2 完整性摘要（签名载荷中的逗号、冒号后空格也不能差）。
/// </summary>
public static class CanonicalJson {
    public static JObject ParseObject(byte[] data, string what) {
        if (data == null) throw new InvalidDataException(what + " 缺失");
        try {
            using JsonTextReader reader = new(new StreamReader(new MemoryStream(data, false), Encoding.UTF8, true));
            reader.DateParseHandling = DateParseHandling.None;
            reader.FloatParseHandling = FloatParseHandling.Double;
            JToken token = JToken.ReadFrom(reader);
            if (token is not JObject obj) throw new InvalidDataException(what + " 不是 JSON 对象");
            return obj;
        } catch (InvalidDataException) {
            throw;
        } catch (Exception ex) {
            throw new InvalidDataException(what + " 解析失败：" + ex.Message, ex);
        }
    }

    public static string Serialize(JToken token) {
        StringBuilder builder = new();
        WriteToken(builder, token);
        return builder.ToString();
    }

    public static string SignaturePayload(JObject settings, JObject manifest, IReadOnlyList<(string Name, long Size, string Hash)> entries, bool v2) {
        JObject payload = new();
        payload["settings"] = settings ?? new JObject();
        JObject cleanManifest = manifest == null ? new JObject() : (JObject)manifest.DeepClone();
        cleanManifest.Remove("signature");
        payload["manifest"] = cleanManifest;
        JArray array = new();
        foreach ((string name, long size, string hash) in entries) {
            array.Add(new JArray(name, size, hash));
        }
        payload["entries"] = array;
        if (v2) payload["scheme"] = "sha1-content";
        return Serialize(payload);
    }

    public static string SignaturePayloadV1(JObject settings, JObject manifest, IReadOnlyList<(string Name, long Size, uint Crc)> entries) {
        JObject payload = new();
        payload["settings"] = settings ?? new JObject();
        JObject cleanManifest = manifest == null ? new JObject() : (JObject)manifest.DeepClone();
        cleanManifest.Remove("signature");
        payload["manifest"] = cleanManifest;
        JArray array = new();
        foreach ((string name, long size, uint crc) in entries) array.Add(new JArray(name, size, (long)crc));
        payload["entries"] = array;
        return Serialize(payload);
    }

    private static void WriteToken(StringBuilder builder, JToken token) {
        if (token == null) { builder.Append("null"); return; }
        switch (token.Type) {
            case JTokenType.Object:
                WriteObject(builder, (JObject)token);
                break;
            case JTokenType.Array:
                builder.Append('[');
                bool first = true;
                foreach (JToken child in (JArray)token) {
                    if (!first) builder.Append(", ");
                    first = false;
                    WriteToken(builder, child);
                }
                builder.Append(']');
                break;
            case JTokenType.String:
                WriteString(builder, token.Value<string>());
                break;
            case JTokenType.Integer:
                WriteInteger(builder, ((JValue)token).Value);
                break;
            case JTokenType.Float:
                WriteFloat(builder, ((JValue)token).Value);
                break;
            case JTokenType.Boolean:
                builder.Append(token.Value<bool>() ? "true" : "false");
                break;
            case JTokenType.Null:
            case JTokenType.Undefined:
                builder.Append("null");
                break;
            default:
                WriteString(builder, token.ToString());
                break;
        }
    }

    private static void WriteObject(StringBuilder builder, JObject obj) {
        List<JProperty> properties = new(obj.Properties());
        properties.Sort((a, b) => CompareCodePoints(a.Name, b.Name));
        builder.Append('{');
        for (int i = 0; i < properties.Count; i++) {
            if (i > 0) builder.Append(", ");
            WriteString(builder, properties[i].Name);
            builder.Append(": ");
            WriteToken(builder, properties[i].Value);
        }
        builder.Append('}');
    }

    private static void WriteInteger(StringBuilder builder, object value) {
        if (value is IFormattable formattable) builder.Append(formattable.ToString(null, CultureInfo.InvariantCulture));
        else builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
    }

    private static void WriteFloat(StringBuilder builder, object value) {
        if (value is decimal dec) {
            builder.Append(dec.ToString(CultureInfo.InvariantCulture));
            return;
        }
        double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (double.IsNaN(number)) { builder.Append("NaN"); return; }
        if (double.IsPositiveInfinity(number)) { builder.Append("Infinity"); return; }
        if (double.IsNegativeInfinity(number)) { builder.Append("-Infinity"); return; }
        string text = number.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains(".") && !text.Contains("E") && !text.Contains("e")) text += ".0";
        text = text.Replace('E', 'e');
        builder.Append(text);
    }

    private static void WriteString(StringBuilder builder, string value) {
        builder.Append('"');
        if (value != null) {
            foreach (char c in value) {
                switch (c) {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (c < 0x20) builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else builder.Append(c);
                        break;
                }
            }
        }
        builder.Append('"');
    }

    private static int CompareCodePoints(string left, string right) {
        int i = 0, j = 0;
        while (i < left.Length && j < right.Length) {
            int a = NextCodePoint(left, ref i);
            int b = NextCodePoint(right, ref j);
            if (a != b) return a < b ? -1 : 1;
        }
        if (i < left.Length) return 1;
        if (j < right.Length) return -1;
        return 0;
    }

    private static int NextCodePoint(string text, ref int index) {
        char first = text[index++];
        if (char.IsHighSurrogate(first) && index < text.Length && char.IsLowSurrogate(text[index])) {
            char second = text[index++];
            return char.ConvertToUtf32(first, second);
        }
        return first;
    }
}
