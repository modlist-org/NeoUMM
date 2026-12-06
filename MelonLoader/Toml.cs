using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace MelonLoader
{
    // A preferences file. Values stay TOML text until an entry reads them, so values no mod reads survive a save unchanged.
    internal sealed class PrefFile
    {
        internal readonly string FilePath;
        bool error;
        List<Toml.Table> tables = new List<Toml.Table>();

        internal PrefFile(string path) => FilePath = Path.GetFullPath(path);

        internal void Load()
        {
            if (error || !File.Exists(FilePath))
                return;
            try
            {
                tables = Toml.Parse(File.ReadAllText(FilePath));
            }
            catch (Exception ex)
            {
                // Saving over a file we could not read would lose its contents.
                error = true;
                MelonLogger.Error($"Error while Loading Preferences from {FilePath}: {ex.Message}. It will not be saved.");
                return;
            }
            MelonPreferences.OnPreferencesLoaded.Invoke(FilePath);
        }

        internal void Save()
        {
            if (error)
                return;
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            // Temp file then a replace, so a failed write keeps the old file. File.Replace is missing on some old Mono
            // builds: then delete-and-move.
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, Toml.Serialize(tables));
            var replaced = false;
            if (File.Exists(FilePath))
            {
                try
                {
                    File.Replace(tmp, FilePath, null);
                    replaced = true;
                }
                catch (Exception e) when (e is NotImplementedException || e is PlatformNotSupportedException || e is IOException)
                {
                    File.Delete(FilePath);
                }
            }
            if (!replaced)
                File.Move(tmp, FilePath);
            MelonPreferences.OnPreferencesSaved.Invoke(FilePath);
        }

        internal Dictionary<string, object> GetTable(string name)
        {
            var result = new Dictionary<string, object>();
            var table = tables.Find(x => x.Name == name);
            if (table == null)
                return null;
            foreach (var value in table.Values)
                result[value.Key] = Toml.ReadValue(value.Raw);
            return result;
        }

        internal void LoadEntry(MelonPreferences_Entry entry)
        {
            try
            {
                var raw = tables.Find(x => x.Name == entry.Category.Identifier)?.Values.Find(x => x.Key == entry.Identifier)?.Raw;
                // MelonLoader writes object values as a [Category.Entry] table.
                var value = raw != null ? Toml.ReadValue(raw) : GetTable(entry.Category.Identifier + "." + entry.Identifier);
                if (value != null)
                    entry.BoxedValue = Toml.To(value, entry.GetReflectedType());
            }
            catch (Exception)
            {
                // A value of another type keeps the default, as in MelonLoader.
            }
        }

        internal void SetValue(string category, string key, string raw, string description, string comment)
        {
            var table = tables.Find(x => x.Name == category);
            if (table == null)
                tables.Add(table = new Toml.Table { Name = category });
            var value = table.Values.Find(x => x.Key == key);
            if (value == null)
                table.Values.Add(value = new Toml.Value { Key = key });
            value.Raw = raw;
            value.Comment = description;
            value.Inline = comment;
            tables.RemoveAll(x => x.Name == category + "." + key);
        }

        internal bool RemoveValue(string category, string key) => tables.Find(x => x.Name == category)?.Values.RemoveAll(x => x.Key == key) > 0;

        internal bool RenameValue(string category, string key, string newKey)
        {
            var values = tables.Find(x => x.Name == category)?.Values;
            var value = values?.Find(x => x.Key == key);
            if (value == null || values.Exists(x => x.Key == newKey))
                return false;
            value.Key = newKey;
            return true;
        }

        internal bool RemoveTable(string name) => tables.RemoveAll(x => x.Name == name) > 0;
    }

    // The TOML that MelonPreferences.cfg uses: tables of key = value, with strings, numbers, booleans, arrays and inline tables.
    internal static class Toml
    {
        internal sealed class Table
        {
            public string Name;
            public string Header;
            public string Comment;
            public readonly List<Value> Values = new List<Value>();
        }

        internal sealed class Value
        {
            public string Key;
            public string Raw;
            public string Comment;
            public string Inline;
        }

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        internal static List<Table> Parse(string text) => new Reader(text).Document();

        internal static object ReadValue(string raw)
        {
            var reader = new Reader(raw);
            var value = reader.Value();
            reader.EndOfLine();
            return value;
        }

        internal static object ParseValue(string raw, Type type) => To(ReadValue(raw), type);

        internal static string Serialize(List<Table> tables)
        {
            var sb = new StringBuilder();
            foreach (var table in tables)
            {
                if (table.Header != null || table.Name != "")
                {
                    if (sb.Length > 0)
                        sb.Append('\n');
                    AppendComment(sb, table.Comment);
                    sb.Append(table.Header ?? "[" + Key(table.Name) + "]").Append('\n');
                }
                foreach (var value in table.Values)
                {
                    AppendComment(sb, value.Comment);
                    sb.Append(Key(value.Key)).Append(" = ").Append(value.Raw);
                    if (!string.IsNullOrEmpty(value.Inline))
                        sb.Append(" # ").Append(value.Inline.Replace('\n', ' '));
                    sb.Append('\n');
                }
            }
            return sb.ToString();
        }

        static void AppendComment(StringBuilder sb, string comment)
        {
            if (string.IsNullOrEmpty(comment))
                return;
            foreach (var line in comment.Replace("\r", "").Split('\n'))
                sb.Append("# ").Append(line).Append('\n');
        }

        static string Key(string key) => key.Length > 0 && key.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == '_' || c == '-')) ? key : Quote(key);

        static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c == 0x7F)
                            sb.Append("\\u").Append(((int)c).ToString("X4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        static bool IsInteger(Type type) => Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt64;

        static string Float(double d, string text)
            => double.IsNaN(d) ? "nan" : double.IsPositiveInfinity(d) ? "inf" : double.IsNegativeInfinity(d) ? "-inf" : text.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0 ? text : text + ".0";

        // Unity values as MelonLoader's support module writes them: arrays of their components, colours in 0-255.
        static object UnityArray(object value) => value switch
        {
            Color c => new[] { c.r * 255f, c.g * 255f, c.b * 255f, c.a * 255f },
            Color32 c => new[] { c.r, c.g, c.b, c.a },
            Vector2 v => new[] { v.x, v.y },
            Vector3 v => new[] { v.x, v.y, v.z },
            Vector4 v => new[] { v.x, v.y, v.z, v.w },
            Quaternion q => new[] { q.x, q.y, q.z, q.w },
            Rect r => new[] { r.x, r.y, r.width, r.height },
            _ => null,
        };

        internal static string Write(object value)
        {
            switch (value)
            {
                case null: return "\"\"";
                case string s: return Quote(s);
                case char c: return Quote(c.ToString());
                case bool b: return b ? "true" : "false";
                case Enum e: return Quote(e.ToString());
                case float f: return Float(f, f.ToString("R", Inv));
                case double d: return Float(d, d.ToString("R", Inv));
                case decimal m: return Float((double)m, m.ToString(Inv));
                case IConvertible i when IsInteger(value.GetType()): return i.ToString(Inv);
                case IDictionary dict: return InlineTable(dict.Keys.Cast<object>().Select(k => new KeyValuePair<string, object>(Convert.ToString(k, Inv), dict[k])));
                case IEnumerable list: return "[" + string.Join(", ", list.Cast<object>().Select(Write).ToArray()) + "]";
            }
            var array = UnityArray(value);
            return array != null ? Write(array) : InlineTable(Members(value.GetType()).Select(m => new KeyValuePair<string, object>(m.Name, Get(m, value))));
        }

        static string InlineTable(IEnumerable<KeyValuePair<string, object>> values)
        {
            var parts = values.Select(x => Key(x.Key) + " = " + Write(x.Value)).ToArray();
            return parts.Length == 0 ? "{}" : "{ " + string.Join(", ", parts) + " }";
        }

        static Exception Mismatch(object value, Type type) => new InvalidCastException($"{value?.GetType().Name ?? "null"} is not {type.Name}");

        static List<object> AsList(object value, Type type) => value as List<object> ?? throw Mismatch(value, type);

        static float[] Floats(object value, Type type, int count)
        {
            var list = AsList(value, type);
            if (list.Count != count)
                throw Mismatch(value, type);
            return list.Select(x => Convert.ToSingle(x, Inv)).ToArray();
        }

        internal static object To(object value, Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type);
            if (underlying != null)
                return To(value, underlying);
            if (type == typeof(object))
                return value;
            if (type == typeof(string))
                return value as string ?? throw Mismatch(value, type);
            if (type == typeof(bool))
                return value is bool ? value : throw Mismatch(value, type);
            if (type.IsEnum)
                return value is string name ? Enum.Parse(type, name, true) : Enum.ToObject(type, Convert.ToInt64(value, Inv));
            if (type == typeof(char))
                return value is string cs && cs.Length == 1 ? cs[0] : throw Mismatch(value, type);
            if (type.IsPrimitive || type == typeof(decimal))
                return value is long || value is ulong || value is double ? Convert.ChangeType(value, type, Inv) : throw Mismatch(value, type);

            if (type == typeof(Color))
            {
                var f = Floats(value, type, 4);
                return new Color(f[0] / 255f, f[1] / 255f, f[2] / 255f, f[3] / 255f);
            }
            if (type == typeof(Color32))
            {
                var f = Floats(value, type, 4);
                return new Color32 { r = (byte)f[0], g = (byte)f[1], b = (byte)f[2], a = (byte)f[3] };
            }
            if (type == typeof(Vector2))
            {
                var f = Floats(value, type, 2);
                return new Vector2(f[0], f[1]);
            }
            if (type == typeof(Vector3))
            {
                var f = Floats(value, type, 3);
                return new Vector3(f[0], f[1], f[2]);
            }
            if (type == typeof(Vector4))
            {
                var f = Floats(value, type, 4);
                return new Vector4(f[0], f[1], f[2], f[3]);
            }
            if (type == typeof(Quaternion))
            {
                var f = Floats(value, type, 4);
                return new Quaternion(f[0], f[1], f[2], f[3]);
            }
            if (type == typeof(Rect))
            {
                var f = Floats(value, type, 4);
                return new Rect(f[0], f[1], f[2], f[3]);
            }

            if (type.IsArray)
            {
                var list = AsList(value, type);
                var array = Array.CreateInstance(type.GetElementType(), list.Count);
                for (var i = 0; i < list.Count; i++)
                    array.SetValue(To(list[i], type.GetElementType()), i);
                return array;
            }
            if (type.IsGenericType && typeof(IDictionary).IsAssignableFrom(type))
            {
                var table = value as Dictionary<string, object> ?? throw Mismatch(value, type);
                var dict = (IDictionary)Activator.CreateInstance(type);
                var keyType = type.GetGenericArguments()[0];
                var valueType = type.GetGenericArguments()[1];
                foreach (var pair in table)
                    dict[keyType.IsAssignableFrom(typeof(string)) ? pair.Key : keyType.IsEnum ? Enum.Parse(keyType, pair.Key, true) : Convert.ChangeType(pair.Key, keyType, Inv)] = To(pair.Value, valueType);
                return dict;
            }
            if (type.IsGenericType && typeof(IList).IsAssignableFrom(type))
            {
                var list = (IList)Activator.CreateInstance(type);
                foreach (var item in AsList(value, type))
                    list.Add(To(item, type.GetGenericArguments()[0]));
                return list;
            }

            // shortcut: other objects map their public fields and settable properties by name; Tomlet attributes are ignored.
            var values = value as Dictionary<string, object> ?? throw Mismatch(value, type);
            var obj = Activator.CreateInstance(type, true);
            foreach (var member in Members(type))
            {
                if (!values.TryGetValue(member.Name, out var memberValue))
                    continue;
                try
                {
                    Set(member, obj, To(memberValue, member is FieldInfo f ? f.FieldType : ((PropertyInfo)member).PropertyType));
                }
                catch (Exception)
                {
                    // A member of another type keeps its default.
                }
            }
            return obj;
        }

        internal static List<MemberInfo> Members(Type type)
            => type.GetFields(BindingFlags.Public | BindingFlags.Instance).Where(f => !f.IsInitOnly && !f.IsLiteral).Cast<MemberInfo>()
                .Concat(type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && p.GetGetMethod() != null && p.GetSetMethod() != null).Cast<MemberInfo>())
                .ToList();

        internal static object Get(MemberInfo member, object obj) => member is FieldInfo f ? f.GetValue(obj) : ((PropertyInfo)member).GetValue(obj, null);

        internal static void Set(MemberInfo member, object obj, object value)
        {
            if (member is FieldInfo f)
                f.SetValue(obj, value);
            else
                ((PropertyInfo)member).SetValue(obj, value, null);
        }

        sealed class Reader
        {
            readonly string s;
            int i;

            public Reader(string s) => this.s = s;

            char C => i < s.Length ? s[i] : '\0';
            bool End => i >= s.Length;

            Exception Error(string what) => new FormatException($"{what} at line {s.Substring(0, Math.Min(i, s.Length)).Count(c => c == '\n') + 1}");

            void Ws()
            {
                while (C == ' ' || C == '\t')
                    i++;
            }

            // Inside arrays: whitespace, newlines and comments.
            void Gap()
            {
                while (true)
                {
                    Ws();
                    if (C == '\r' || C == '\n')
                        i++;
                    else if (C == '#')
                        CommentText();
                    else
                        return;
                }
            }

            void Expect(char c)
            {
                if (C != c)
                    throw Error($"Expected '{c}'");
                i++;
            }

            string CommentText()
            {
                i++;
                if (C == ' ')
                    i++;
                var start = i;
                while (!End && C != '\n')
                    i++;
                var text = s.Substring(start, i - start).TrimEnd('\r');
                if (!End)
                    i++;
                return text;
            }

            public void EndOfLine()
            {
                Ws();
                if (C == '#')
                {
                    CommentText();
                    return;
                }
                if (C == '\r')
                    i++;
                if (End)
                    return;
                Expect('\n');
            }

            public List<Table> Document()
            {
                var current = new Table { Name = "" };
                var tables = new List<Table> { current };
                var comments = new List<string>();
                while (!End)
                {
                    Ws();
                    if (C == '\r' || C == '\n')
                    {
                        i++;
                        continue;
                    }
                    if (C == '#')
                    {
                        comments.Add(CommentText());
                        continue;
                    }
                    if (C == '[')
                    {
                        var start = i;
                        var arrayTable = i + 1 < s.Length && s[i + 1] == '[';
                        i += arrayTable ? 2 : 1;
                        Ws();
                        var name = Key();
                        Ws();
                        Expect(']');
                        if (arrayTable)
                            Expect(']');
                        tables.Add(current = new Table { Name = name, Header = s.Substring(start, i - start), Comment = Join(comments) });
                        EndOfLine();
                        continue;
                    }
                    var key = Key();
                    Ws();
                    Expect('=');
                    Ws();
                    var valueStart = i;
                    Value();
                    var raw = s.Substring(valueStart, i - valueStart).Trim();
                    Ws();
                    string inline = null;
                    if (C == '#')
                        inline = CommentText();
                    else
                        EndOfLine();
                    current.Values.Add(new Value { Key = key, Raw = raw, Comment = Join(comments), Inline = inline });
                }
                return tables;
            }

            static string Join(List<string> comments)
            {
                var text = comments.Count == 0 ? null : string.Join("\n", comments.ToArray());
                comments.Clear();
                return text;
            }

            // A key, dotted parts joined with '.'.
            string Key()
            {
                var parts = new List<string>();
                while (true)
                {
                    Ws();
                    if (C == '"')
                        parts.Add(Basic());
                    else if (C == '\'')
                        parts.Add(Literal());
                    else
                    {
                        var start = i;
                        while (!End && (char.IsLetterOrDigit(C) || C == '_' || C == '-'))
                            i++;
                        if (start == i)
                            throw Error("Expected a key");
                        parts.Add(s.Substring(start, i - start));
                    }
                    Ws();
                    if (C != '.')
                        return string.Join(".", parts.ToArray());
                    i++;
                }
            }

            public object Value()
            {
                switch (C)
                {
                    case '"':
                        return string.CompareOrdinal(s, i, "\"\"\"", 0, 3) == 0 ? Multiline('"') : Basic();
                    case '\'':
                        return string.CompareOrdinal(s, i, "'''", 0, 3) == 0 ? Multiline('\'') : Literal();
                    case '[':
                    {
                        i++;
                        var list = new List<object>();
                        while (true)
                        {
                            Gap();
                            if (C == ']')
                            {
                                i++;
                                return list;
                            }
                            list.Add(Value());
                            Gap();
                            if (C == ',')
                                i++;
                            else if (C != ']')
                                throw Error("Expected ',' or ']'");
                        }
                    }
                    case '{':
                    {
                        i++;
                        var table = new Dictionary<string, object>();
                        Ws();
                        if (C == '}')
                        {
                            i++;
                            return table;
                        }
                        while (true)
                        {
                            var key = Key();
                            Expect('=');
                            Ws();
                            table[key] = Value();
                            Ws();
                            if (C == '}')
                            {
                                i++;
                                return table;
                            }
                            Expect(',');
                        }
                    }
                    default:
                    {
                        var start = i;
                        while (!End && ",]}#\r\n".IndexOf(C) < 0)
                            i++;
                        var token = s.Substring(start, i - start).Trim();
                        if (token.Length == 0)
                            throw Error("Expected a value");
                        return Scalar(token);
                    }
                }
            }

            static object Scalar(string token)
            {
                if (token == "true")
                    return true;
                if (token == "false")
                    return false;
                var t = token.Replace("_", "");
                switch (t)
                {
                    case "inf": case "+inf": return double.PositiveInfinity;
                    case "-inf": return double.NegativeInfinity;
                    case "nan": case "+nan": case "-nan": return double.NaN;
                }
                if (t.Length > 2 && t[0] == '0' && "xob".IndexOf(t[1]) >= 0)
                    return Convert.ToInt64(t.Substring(2), t[1] == 'x' ? 16 : t[1] == 'o' ? 8 : 2);
                if (long.TryParse(t, NumberStyles.AllowLeadingSign, Inv, out var l))
                    return l;
                if (ulong.TryParse(t, NumberStyles.None, Inv, out var u))
                    return u;
                if (t.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0 && double.TryParse(t, NumberStyles.Float, Inv, out var d))
                    return d;
                // Dates and times stay text.
                return token;
            }

            string Basic()
            {
                i++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (End || C == '\n')
                        throw Error("Unterminated string");
                    var c = s[i++];
                    if (c == '"')
                        return sb.ToString();
                    if (c == '\\')
                        Escape(sb);
                    else
                        sb.Append(c);
                }
            }

            string Literal()
            {
                i++;
                var end = s.IndexOf('\'', i);
                var newline = s.IndexOf('\n', i);
                if (end < 0 || newline >= 0 && newline < end)
                    throw Error("Unterminated string");
                var text = s.Substring(i, end - i);
                i = end + 1;
                return text;
            }

            string Multiline(char quote)
            {
                var delimiter = new string(quote, 3);
                i += 3;
                if (C == '\r')
                    i++;
                if (C == '\n')
                    i++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (End)
                        throw Error("Unterminated string");
                    if (string.CompareOrdinal(s, i, delimiter, 0, 3) == 0)
                    {
                        i += 3;
                        // Up to two quotes may end the content just before the delimiter.
                        for (var n = 0; n < 2 && C == quote; n++, i++)
                            sb.Append(quote);
                        return sb.ToString();
                    }
                    var c = s[i++];
                    if (quote == '"' && c == '\\')
                    {
                        if (C == ' ' || C == '\t' || C == '\r' || C == '\n')
                        {
                            // Line-ending backslash: drop the newline and leading whitespace.
                            while (C == ' ' || C == '\t' || C == '\r' || C == '\n')
                                i++;
                        }
                        else
                            Escape(sb);
                    }
                    else
                        sb.Append(c);
                }
            }

            void Escape(StringBuilder sb)
            {
                if (End)
                    throw Error("Unterminated string");
                var c = s[i++];
                switch (c)
                {
                    case 'b': sb.Append('\b'); break;
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'u':
                    case 'U':
                        var length = c == 'u' ? 4 : 8;
                        if (i + length > s.Length)
                            throw Error("Bad escape");
                        sb.Append(char.ConvertFromUtf32(int.Parse(s.Substring(i, length), NumberStyles.HexNumber, Inv)));
                        i += length;
                        break;
                    default:
                        throw Error($"Bad escape '\\{c}'");
                }
            }
        }
    }
}
