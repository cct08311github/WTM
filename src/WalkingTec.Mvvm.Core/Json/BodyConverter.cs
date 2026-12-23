using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using WalkingTec.Mvvm.Core.Extensions;

namespace WalkingTec.Mvvm.Core.Json
{
    /// <summary>
    /// StringIgnoreLTGTConvert
    /// 忽略客户端提交的 &lt;及&gt;字符
    /// </summary>
    public class BodyConverter : JsonConverter<PostedBody>
    {
        public override PostedBody Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var rv = new PostedBody();
            rv.ProNames = new List<string>();
            rv.RowIds = new Dictionary<string, string>();
            // only an object has fields; any other value is read to its end and describes nothing
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return rv;
            }
            // the names already in ProNames: a body can have many rows, so the list is not searched for every name
            var known = new HashSet<string>();
            // the arrays the reader is inside of: name, depth of the array token and index of the current element
            var arrays = new Stack<(string Name, int Depth, int Index)>();
            string rowId = null;
            List<string> prefix = new List<string>();
            int depth = 0;
            string lastObjecName = "";
            int insideArray = 0;
            while (true)
            {
                // the value of a row's id
                if (rowId != null)
                {
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        rv.RowIds[rowId] = reader.GetString();
                    }
                    else if (reader.TokenType == JsonTokenType.Number)
                    {
                        rv.RowIds[rowId] = reader.TryGetInt64(out var number) ? number.ToString(CultureInfo.InvariantCulture) : "";
                    }
                    rowId = null;
                }
                // a value directly inside an array is its next element, also when it is null: the model binder counts it too
                bool isElement = arrays.Count > 0 && reader.CurrentDepth == arrays.Peek().Depth + 1
                    && reader.TokenType != JsonTokenType.EndObject && reader.TokenType != JsonTokenType.EndArray && reader.TokenType != JsonTokenType.PropertyName;
                if (isElement)
                {
                    var array = arrays.Pop();
                    arrays.Push((array.Name, array.Depth, array.Index + 1));
                    prefix[prefix.Count - 1] = $"{array.Name}[{array.Index + 1}]";
                }
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    insideArray++;
                    depth++;
                    prefix.Add(lastObjecName + "[0]");
                    arrays.Push((lastObjecName, reader.CurrentDepth, -1));
                }
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    insideArray--;
                    depth--;
                    arrays.Pop();
                    prefix.RemoveAt(prefix.Count - 1);
                }
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    if (insideArray == 0)
                    {
                        depth++;
                        prefix.Add(lastObjecName);
                        if (rv.ProNames.Count > 0)
                        {
                            known.Remove(rv.ProNames[rv.ProNames.Count - 1]);
                            rv.ProNames.RemoveAt(rv.ProNames.Count - 1);
                        }
                    }
                    else
                    {
                        // an object inside a row (not a row itself) is not described
                        if (isElement == false)
                        {
                            reader.TrySkip();
                            reader.Read();
                            continue;
                        }
                    }
                }
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    var pname = reader.GetString();
                    lastObjecName = pname;
                    var p = prefix.Take(depth).ToSepratedString(seperator: ".");
                    if (string.IsNullOrEmpty(p) == false)
                    {
                        pname = p + "." + pname;
                    }
                    if (known.Add(pname))
                    {
                        rv.ProNames.Add(pname);
                    }
                    if (insideArray > 0 && string.Equals(lastObjecName, "ID", StringComparison.OrdinalIgnoreCase))
                    {
                        rowId = pname;
                    }
                }
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (insideArray == 0)
                    {
                        depth--;
                        prefix.RemoveAt(prefix.Count - 1);
                    }
                    if (reader.IsFinalBlock == true && reader.CurrentDepth == 0)
                    {
                        reader.Read();
                        break;
                    }
                }
                if (reader.Read() == false)
                {
                    break;
                }
            }
            return rv;
        }


        public override void Write(Utf8JsonWriter writer, PostedBody value, JsonSerializerOptions options)
        {
            return;
        }

    }

    public class PostedBody
    {
        /// <summary>
        /// The names of the posted properties. The objects of an array are recorded with their index, for example <c>Entity.Majors[1].MajorCode</c>
        /// </summary>
        public List<string> ProNames { get; set; }

        /// <summary>
        /// The posted ids of the objects in arrays, by the name in <see cref="ProNames"/> (<c>Entity.Majors[1].ID</c>)
        /// </summary>
        public Dictionary<string, string> RowIds { get; set; }
    }
}
