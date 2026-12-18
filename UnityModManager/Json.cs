using System;
using System.Collections.Generic;
using System.Text;
using System.Collections;
using System.Reflection;
using System.Runtime.Serialization;

namespace TinyJson
{
    // Really simple JSON parser in ~300 lines
    // - Attempts to parse JSON files with minimal GC allocation
    // - Nice and simple "[1,2,3]".FromJson<List<int>>() API
    // - Classes and structs can be parsed too!
    //      class Foo { public int Value; }
    //      "{\"Value\":10}".FromJson<Foo>()
    // - Can parse JSON without type information into Dictionary<string,object> and List<object> e.g.
    //      "[1,2,3]".FromJson<object>().GetType() == typeof(List<object>)
    //      "{\"Value\":10}".FromJson<object>().GetType() == typeof(Dictionary<string,object>)
    // - No JIT Emit support to support AOT compilation on iOS
    // - Attempts are made to NOT throw an exception if the JSON is corrupted or invalid: returns null instead.
    // - Only public fields and property setters on classes/structs will be written to
    //
    // Limitations:
    // - No JIT Emit support to parse structures quickly
    // - Limited to parsing <2GB JSON files (due to int.MaxValue)
    // - Parsing of abstract classes or interfaces is NOT supported and will throw an exception.
    public static class JSONParser
    {
        struct Slice
        {
            public int Start;
            public int Length;

            public Slice(int start, int length)
            {
                Start = start;
                Length = length;
            }
        }

        [ThreadStatic] static Stack<List<Slice>> splitArrayPool;
        [ThreadStatic] static StringBuilder stringBuilder;
        [ThreadStatic] static Dictionary<Type, Dictionary<string, FieldInfo>> fieldInfoCache;
        [ThreadStatic] static Dictionary<Type, Dictionary<string, PropertyInfo>> propertyInfoCache;

        static void EnsureThreadStatics()
        {
            if (propertyInfoCache == null)
                propertyInfoCache = new Dictionary<Type, Dictionary<string, PropertyInfo>>();
            if (fieldInfoCache == null)
                fieldInfoCache = new Dictionary<Type, Dictionary<string, FieldInfo>>();
            if (stringBuilder == null)
                stringBuilder = new StringBuilder();
            if (splitArrayPool == null)
                splitArrayPool = new Stack<List<Slice>>();
        }

        public static T FromJson<T>(this string json) => FromJson<T>(json, false);

        internal static T FromJson<T>(string json, bool checkFields)
        {
            if (string.IsNullOrEmpty(json))
                return default(T);

            EnsureThreadStatics();

            var slice = TrimSlice(json, 0, json.Length);
            if (slice.Length == 0)
                return default(T);

            var result = ParseValue(typeof(T), json, slice.Start, slice.Length, checkFields);
            return result == null ? default(T) : (T)result;
        }

        static Slice TrimSlice(string json, int start, int length)
        {
            int end = start + length;
            while (start < end && char.IsWhiteSpace(json[start]))
                start++;
            while (end > start && char.IsWhiteSpace(json[end - 1]))
                end--;
            return new Slice(start, end - start);
        }

        static bool EqualsLiteral(string json, int start, int length, string literal)
        {
            if (length != literal.Length)
                return false;
            return string.CompareOrdinal(json, start, literal, 0, length) == 0;
        }

        static int SkipString(string json, int startIdx, int end)
        {
            for (int i = startIdx + 1; i < end; i++)
            {
                char c = json[i];
                if (c == '\\')
                {
                    if (i + 1 >= end)
                        break;
                    i++;
                }
                else if (c == '"')
                {
                    return i;
                }
            }
            return end;
        }

        //Splits { <value>:<value>, <value>:<value> } and [ <value>, <value> ] into a list of <value> slices
        static List<Slice> Split(string json, int start, int length)
        {
            List<Slice> splitArray = splitArrayPool.Count > 0 ? splitArrayPool.Pop() : new List<Slice>();
            splitArray.Clear();
            if (length <= 2)
                return splitArray;

            int innerStart = start + 1;
            int innerEnd = start + length - 1;
            while (innerStart < innerEnd && char.IsWhiteSpace(json[innerStart]))
                innerStart++;
            if (innerStart >= innerEnd)
                return splitArray;

            int parseDepth = 0;
            int elemStart = innerStart;
            for (int i = innerStart; i < innerEnd; i++)
            {
                switch (json[i])
                {
                    case '[':
                    case '{':
                        parseDepth++;
                        break;
                    case ']':
                    case '}':
                        parseDepth--;
                        break;
                    case '"':
                        i = SkipString(json, i, innerEnd);
                        break;
                    case ',':
                    case ':':
                        if (parseDepth == 0)
                        {
                            splitArray.Add(TrimSlice(json, elemStart, i - elemStart));
                            elemStart = i + 1;
                        }
                        break;
                }
            }

            splitArray.Add(TrimSlice(json, elemStart, innerEnd - elemStart));
            return splitArray;
        }

        static string ParseString(string json, int start, int length)
        {
            if (length == 0 || EqualsLiteral(json, start, length, "null"))
                return null;
            if (length <= 2)
                return string.Empty;
            int contentStart = start + 1;
            int contentLen = length - 2;
            int firstEscape = json.IndexOf('\\', contentStart, contentLen);
            if (firstEscape < 0)
                return json.Substring(contentStart, contentLen);

            stringBuilder.Length = 0;
            if (firstEscape > contentStart)
                stringBuilder.Append(json, contentStart, firstEscape - contentStart);

            int end = start + length - 1;
            for (int i = firstEscape; i < end; ++i)
            {
                if (json[i] == '\\' && i + 1 < end)
                {
                    int j = "\"\\nrtbf/".IndexOf(json[i + 1]);
                    if (j >= 0)
                    {
                        stringBuilder.Append("\"\\\n\r\t\b\f/"[j]);
                        ++i;
                        continue;
                    }
                    if (json[i + 1] == 'u' && i + 5 < end)
                    {
                        UInt32 c = 0;
                        if (UInt32.TryParse(json.Substring(i + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out c))
                        {
                            stringBuilder.Append((char)c);
                            i += 5;
                            continue;
                        }
                    }
                }
                stringBuilder.Append(json[i]);
            }
            return stringBuilder.ToString();
        }

        internal static object ParseValue(Type type, string json)
        {
            if (string.IsNullOrEmpty(json))
                return null;
            EnsureThreadStatics();
            var slice = TrimSlice(json, 0, json.Length);
            return ParseValue(type, json, slice.Start, slice.Length);
        }

        static object ParseValue(Type type, string json, int start, int length, bool checkFields = false)
        {
            if (checkFields && length == 0)
                throw new FormatException("Missing field value.");
            if (length == 0 || EqualsLiteral(json, start, length, "null"))
            {
                return null;
            }
            if (type == typeof(string))
            {
                if (checkFields && (length < 2 || json[start] != '"' || SkipString(json, start, start + length) != start + length - 1))
                    throw new FormatException("Expected a string.");
                return ParseString(json, start, length);
            }
            if (type.IsPrimitive)
            {
                var result = Convert.ChangeType(json.Substring(start, length), type, System.Globalization.CultureInfo.InvariantCulture);
                return result;
            }
            if (type == typeof(decimal))
            {
                decimal result;
                decimal.TryParse(json.Substring(start, length), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result);
                return result;
            }
            if (type.IsEnum)
            {
                string enumText = (json[start] == '"' && length >= 2)
                    ? json.Substring(start + 1, length - 2)
                    : json.Substring(start, length);
                try
                {
                    return Enum.Parse(type, enumText, false);
                }
                catch
                {
                    return Enum.ToObject(type, 0);
                }
            }
            if (type.IsArray)
            {
                Type arrayType = type.GetElementType();
                if (json[start] != '[' || json[start + length - 1] != ']')
                {
                    if (checkFields)
                        throw new FormatException("Expected an array.");
                    return null;
                }

                List<Slice> elems = Split(json, start, length);
                try
                {
                    Array newArray = Array.CreateInstance(arrayType, elems.Count);
                    for (int i = 0; i < elems.Count; i++)
                        newArray.SetValue(ParseValue(arrayType, json, elems[i].Start, elems[i].Length, checkFields), i);
                    return newArray;
                }
                finally
                {
                    splitArrayPool.Push(elems);
                }
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                Type listType = type.GetGenericArguments()[0];
                if (json[start] != '[' || json[start + length - 1] != ']')
                    return null;

                List<Slice> elems = Split(json, start, length);
                try
                {
                    var list = (IList)type.GetConstructor(new Type[] { typeof(int) }).Invoke(new object[] { elems.Count });
                    for (int i = 0; i < elems.Count; i++)
                        list.Add(ParseValue(listType, json, elems[i].Start, elems[i].Length));
                    return list;
                }
                finally
                {
                    splitArrayPool.Push(elems);
                }
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                Type keyType, valueType;
                {
                    Type[] args = type.GetGenericArguments();
                    keyType = args[0];
                    valueType = args[1];
                }

                //Refuse to parse dictionary keys that aren't of type string
                if (keyType != typeof(string))
                    return null;
                //Must be a valid dictionary element
                if (json[start] != '{' || json[start + length - 1] != '}')
                    return null;
                //The list is split into key/value pairs only, this means the split must be divisible by 2 to be valid JSON
                List<Slice> elems = Split(json, start, length);
                try
                {
                    if (elems.Count % 2 != 0)
                        return null;

                    var dictionary = (IDictionary)type.GetConstructor(new Type[] { typeof(int) }).Invoke(new object[] { elems.Count / 2 });
                    for (int i = 0; i < elems.Count; i += 2)
                    {
                        if (elems[i].Length <= 2)
                            continue;
                        string keyValue = ParseString(json, elems[i].Start, elems[i].Length);
                        if (keyValue == null)
                            continue;
                        object val = ParseValue(valueType, json, elems[i + 1].Start, elems[i + 1].Length);
                        dictionary[keyValue] = val;
                    }
                    return dictionary;
                }
                finally
                {
                    splitArrayPool.Push(elems);
                }
            }
            if (type == typeof(object))
            {
                return ParseAnonymousValue(json, start, length);
            }
            if (json[start] == '{' && json[start + length - 1] == '}')
            {
                return ParseObject(type, json, start, length, checkFields);
            }

            return null;
        }

        static object ParseAnonymousValue(string json, int start, int length)
        {
            if (length == 0)
                return null;
            char first = json[start];
            char last = json[start + length - 1];
            if (first == '{' && last == '}')
            {
                List<Slice> elems = Split(json, start, length);
                try
                {
                    if (elems.Count % 2 != 0)
                        return null;
                    var dict = new Dictionary<string, object>(elems.Count / 2);
                    for (int i = 0; i < elems.Count; i += 2)
                    {
                        if (elems[i].Length < 2)
                            continue;
                        string key = ParseString(json, elems[i].Start, elems[i].Length);
                        if (key == null)
                            continue;
                        dict[key] = ParseAnonymousValue(json, elems[i + 1].Start, elems[i + 1].Length);
                    }
                    return dict;
                }
                finally
                {
                    splitArrayPool.Push(elems);
                }
            }
            if (first == '[' && last == ']')
            {
                List<Slice> items = Split(json, start, length);
                try
                {
                    var finalList = new List<object>(items.Count);
                    for (int i = 0; i < items.Count; i++)
                        finalList.Add(ParseAnonymousValue(json, items[i].Start, items[i].Length));
                    return finalList;
                }
                finally
                {
                    splitArrayPool.Push(items);
                }
            }
            if (first == '"' && last == '"')
            {
                return ParseString(json, start, length);
            }
            if (char.IsDigit(first) || first == '-')
            {
                string numStr = json.Substring(start, length);
                if (json.IndexOf('.', start, length) >= 0)
                {
                    double result;
                    double.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result);
                    return result;
                }
                else
                {
                    int result;
                    int.TryParse(numStr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out result);
                    return result;
                }
            }
            if (EqualsLiteral(json, start, length, "true"))
                return true;
            if (EqualsLiteral(json, start, length, "false"))
                return false;
            // handles json == "null" as well as invalid JSON
            return null;
        }

        static Dictionary<string, T> CreateMemberNameDictionary<T>(T[] members) where T : MemberInfo
        {
            Dictionary<string, T> nameToMember = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < members.Length; i++)
            {
                T member = members[i];
                string name = member.Name;
                if (member.GetCustomAttributes(typeof(IgnoreJsonAttribute), false).Length == 0)
                    nameToMember.Add(name, member);
            }

            return nameToMember;
        }

        static object ParseObject(Type type, string json, int start, int length, bool checkFields)
        {
            object instance = FormatterServices.GetUninitializedObject(type);

            //The list is split into key/value pairs only, this means the split must be divisible by 2 to be valid JSON
            List<Slice> elems = Split(json, start, length);
            try
            {
                if (elems.Count % 2 != 0)
                    return instance;

                Dictionary<string, FieldInfo> nameToField;
                Dictionary<string, PropertyInfo> nameToProperty;
                if (!fieldInfoCache.TryGetValue(type, out nameToField))
                {
                    nameToField = CreateMemberNameDictionary(type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.FlattenHierarchy));
                    fieldInfoCache.Add(type, nameToField);
                }
                if (!propertyInfoCache.TryGetValue(type, out nameToProperty))
                {
                    nameToProperty = CreateMemberNameDictionary(type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.FlattenHierarchy));
                    propertyInfoCache.Add(type, nameToProperty);
                }

                var seen = checkFields ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
                for (int i = 0; i < elems.Count; i += 2)
                {
                    var field = elems[i];
                    if (!checkFields && field.Length <= 2)
                        continue;
                    string key = checkFields ? (string)ParseValue(typeof(string), json, field.Start, field.Length, true)
                        : json.Substring(field.Start + 1, field.Length - 2);
                    if (checkFields && (key == null || !seen.Add(key)))
                        throw new FormatException($"Invalid or duplicate field '{key}'.");
                    Slice val = elems[i + 1];

                    FieldInfo fieldInfo;
                    PropertyInfo propertyInfo;
                    if (nameToField.TryGetValue(key, out fieldInfo))
                        fieldInfo.SetValue(instance, ParseValue(fieldInfo.FieldType, json, val.Start, val.Length, checkFields));
                    else if (nameToProperty.TryGetValue(key, out propertyInfo))
                        propertyInfo.SetValue(instance, ParseValue(propertyInfo.PropertyType, json, val.Start, val.Length), null);
                }

                return instance;
            }
            finally
            {
                splitArrayPool.Push(elems);
            }
        }
    }

    //Really simple JSON writer
    //- Outputs JSON structures from an object
    //- Really simple API (new List<int> { 1, 2, 3 }).ToJson() == "[1,2,3]"
    //- Will only output public fields and property getters on objects
    public static class JSONWriter
    {
        public static string ToJson(this object item)
        {
            StringBuilder stringBuilder = new StringBuilder();
            AppendValue(stringBuilder, item);
            return stringBuilder.ToString();
        }

        static void AppendValue(StringBuilder stringBuilder, object item)
        {
            if (item == null)
            {
                stringBuilder.Append("null");
                return;
            }

            Type type = item.GetType();
            if (type == typeof(string))
            {
                stringBuilder.Append('"');
                string str = (string)item;
                for (int i = 0; i < str.Length; ++i)
                    if (str[i] < ' ' || str[i] == '"' || str[i] == '\\')
                    {
                        stringBuilder.Append('\\');
                        int j = "\"\\\n\r\t\b\f".IndexOf(str[i]);
                        if (j >= 0)
                            stringBuilder.Append("\"\\nrtbf"[j]);
                        else
                            stringBuilder.AppendFormat("u{0:X4}", (UInt32)str[i]);
                    }
                    else
                        stringBuilder.Append(str[i]);
                stringBuilder.Append('"');
            }
            else if (type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
                || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong))
            {
                stringBuilder.Append(Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (type == typeof(decimal))
            {
                stringBuilder.Append(((decimal)item).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (type == typeof(float))
            {
                stringBuilder.Append(((float)item).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (type == typeof(double))
            {
                stringBuilder.Append(((double)item).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (type == typeof(bool))
            {
                stringBuilder.Append(((bool)item) ? "true" : "false");
            }
            else if (type.IsEnum)
            {
                stringBuilder.Append('"');
                stringBuilder.Append(Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture));
                stringBuilder.Append('"');
            }
            else if (item is IList)
            {
                stringBuilder.Append('[');
                bool isFirst = true;
                IList list = item as IList;
                for (int i = 0; i < list.Count; i++)
                {
                    if (isFirst)
                        isFirst = false;
                    else
                        stringBuilder.Append(',');
                    AppendValue(stringBuilder, list[i]);
                }
                stringBuilder.Append(']');
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                Type keyType = type.GetGenericArguments()[0];

                //Refuse to output dictionary keys that aren't of type string
                if (keyType != typeof(string))
                {
                    stringBuilder.Append("{}");
                    return;
                }

                stringBuilder.Append('{');
                IDictionary dict = item as IDictionary;
                bool isFirst = true;
                foreach (object key in dict.Keys)
                {
                    if (isFirst)
                        isFirst = false;
                    else
                        stringBuilder.Append(',');
                    AppendValue(stringBuilder, (string)key);
                    stringBuilder.Append(':');
                    AppendValue(stringBuilder, dict[key]);
                }
                stringBuilder.Append('}');
            }
            else
            {
                stringBuilder.Append('{');

                bool isFirst = true;
                FieldInfo[] fieldInfos = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.FlattenHierarchy);
                for (int i = 0; i < fieldInfos.Length; i++)
                {
                    if (fieldInfos[i].GetCustomAttributes(typeof(IgnoreJsonAttribute), false).Length > 0)
                        continue;

                    object value = fieldInfos[i].GetValue(item);
                    if (value != null)
                    {
                        if (isFirst)
                            isFirst = false;
                        else
                            stringBuilder.Append(',');
                        stringBuilder.Append('\"');
                        stringBuilder.Append(GetMemberName(fieldInfos[i]));
                        stringBuilder.Append("\":");
                        AppendValue(stringBuilder, value);
                    }
                }
                PropertyInfo[] propertyInfo = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.FlattenHierarchy);
                for (int i = 0; i < propertyInfo.Length; i++)
                {
                    if (propertyInfo[i].GetCustomAttributes(typeof(IgnoreJsonAttribute), false).Length > 0)
                        continue;

                    object value = propertyInfo[i].GetValue(item, null);
                    if (value != null)
                    {
                        if (isFirst)
                            isFirst = false;
                        else
                            stringBuilder.Append(',');
                        stringBuilder.Append('\"');
                        stringBuilder.Append(GetMemberName(propertyInfo[i]));
                        stringBuilder.Append("\":");
                        AppendValue(stringBuilder, value);
                    }
                }

                stringBuilder.Append('}');
            }
        }

        static string GetMemberName(MemberInfo member)
        {
            return member.Name;
        }
    }

    /// <summary>
    /// [0.26.0]
    /// </summary>
    public class IgnoreJsonAttribute : Attribute { }
}
