using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Toolbox.Core.ViewModels;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// Reads and writes the objects of the editor as JSON, by reflection.
    /// </summary>
    public static class McpJson
    {
        public const int MAX_RESULT_CHARS = 150000;
        const int MAX_STRING = 2000;

        /// <summary>Resolves a node reference ({"node": "node_123"}) to the object behind the node.</summary>
        public static Func<string, object> ResolveNodeTag;

        #region Read

        public static JToken Serialize(object value, int depth, int maxItems = 100)
        {
            if (value == null)
                return JValue.CreateNull();

            Type type = value.GetType();

            if (value is string s)
                return s.Length > MAX_STRING ? s.Substring(0, MAX_STRING) + "..." : s;
            if (value is bool b) return b;
            if (value is char c) return c.ToString();
            if (type.IsEnum) return value.ToString();
            if (value is float f) return float.IsNaN(f) || float.IsInfinity(f) ? (JToken)f.ToString() : f;
            if (value is double d) return double.IsNaN(d) || double.IsInfinity(d) ? (JToken)d.ToString() : d;
            if (type.IsPrimitive || value is decimal) return JToken.FromObject(value);
            if (value is JToken token) return token;

            var vector = VectorToArray(value);
            if (vector != null)
                return vector;

            if (value is NodeBase node)
                return new JObject() { ["node"] = McpTools.NodeId(node), ["header"] = McpTools.HeaderOf(node) };
            if (value is Delegate || value is Type || value is System.IO.Stream || value is IntPtr
                || value is Assembly || value is MemberInfo || value is System.Threading.Tasks.Task)
                return $"<{type.Name}>";
            if (value is DateTime time) return time.ToString("o");
            if (value is Guid guid) return guid.ToString();

            if (value is byte[] bytes)
                return $"<{bytes.Length} bytes>";

            if (depth <= 0)
                return Summary(value);

            if (value is IDictionary dictionary)
            {
                var obj = new JObject();
                int count = 0;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (count++ >= maxItems)
                    {
                        obj["..."] = $"{dictionary.Count - maxItems} more";
                        break;
                    }
                    obj[entry.Key?.ToString() ?? "null"] = Serialize(entry.Value, depth - 1, maxItems);
                }
                return obj;
            }
            if (value is IEnumerable enumerable)
            {
                var array = new JArray();
                int count = 0;
                foreach (var item in enumerable)
                {
                    if (count++ >= maxItems)
                    {
                        array.Add("... more items. Read them through their index in the path.");
                        break;
                    }
                    array.Add(Serialize(item, depth - 1, maxItems));
                }
                return array;
            }

            var result = new JObject() { ["$type"] = type.Name };
            foreach (var member in GetMembers(type))
            {
                Type memberType = MemberType(member);
                if (typeof(Delegate).IsAssignableFrom(memberType))
                    continue;

                object memberValue;
                try
                {
                    memberValue = GetValue(member, value);
                }
                catch
                {
                    continue; //A getter that needs state the object does not have.
                }
                result[member.Name] = Serialize(memberValue, depth - 1, maxItems);
            }
            return result;
        }

        static JToken Summary(object value)
        {
            Type type = value.GetType();
            if (value is ICollection collection)
                return $"<{type.Name}: {collection.Count} items>";

            //Use the text of the object if its type gives one.
            var toString = type.GetMethod("ToString", Type.EmptyTypes);
            if (toString != null && toString.DeclaringType != typeof(object) && toString.DeclaringType != typeof(ValueType))
            {
                try { return $"<{type.Name}: {value}>"; } catch { }
            }
            return $"<{type.Name}>";
        }

        static JArray VectorToArray(object value)
        {
            switch (value)
            {
                case OpenTK.Vector2 v: return new JArray(v.X, v.Y);
                case OpenTK.Vector3 v: return new JArray(v.X, v.Y, v.Z);
                case OpenTK.Vector4 v: return new JArray(v.X, v.Y, v.Z, v.W);
                case OpenTK.Quaternion v: return new JArray(v.X, v.Y, v.Z, v.W);
                case System.Numerics.Vector2 v: return new JArray(v.X, v.Y);
                case System.Numerics.Vector3 v: return new JArray(v.X, v.Y, v.Z);
                case System.Numerics.Vector4 v: return new JArray(v.X, v.Y, v.Z, v.W);
            }

            //Vector types of the file libraries, such as ByamlVector3F.
            Type type = value.GetType();
            if (type.Name.Contains("Vector") && !type.IsPrimitive)
            {
                var array = new JArray();
                foreach (string name in new[] { "X", "Y", "Z", "W" })
                {
                    var member = FindMember(type, name);
                    if (member == null)
                        break;
                    array.Add(JToken.FromObject(GetValue(member, value)));
                }
                if (array.Count >= 2)
                    return array;
            }
            return null;
        }

        static IEnumerable<MemberInfo> GetMembers(Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            foreach (var property in type.GetProperties(flags))
            {
                if (property.CanRead && property.GetIndexParameters().Length == 0)
                    yield return property;
            }
            foreach (var field in type.GetFields(flags))
                yield return field;
        }

        static MemberInfo FindMember(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            for (int pass = 0; pass < 2; pass++)
            {
                var comparison = pass == 0 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                for (Type t = type; t != null; t = t.BaseType)
                {
                    var property = t.GetProperties(flags | BindingFlags.DeclaredOnly)
                        .FirstOrDefault(x => x.Name.Equals(name, comparison) && x.GetIndexParameters().Length == 0);
                    if (property != null)
                        return property;
                    var field = t.GetFields(flags | BindingFlags.DeclaredOnly).FirstOrDefault(x => x.Name.Equals(name, comparison));
                    if (field != null)
                        return field;
                }
            }
            return null;
        }

        static Type MemberType(MemberInfo member)
        {
            return member is PropertyInfo property ? property.PropertyType : ((FieldInfo)member).FieldType;
        }

        static object GetValue(MemberInfo member, object target)
        {
            if (member is PropertyInfo property)
                return property.GetValue(property.GetMethod.IsStatic ? null : target);
            var field = (FieldInfo)member;
            return field.GetValue(field.IsStatic ? null : target);
        }

        static void SetValue(MemberInfo member, object target, object value)
        {
            if (member is PropertyInfo property)
            {
                if (!property.CanWrite)
                    throw new McpException($"{property.Name} cannot be written.");
                property.SetValue(property.SetMethod.IsStatic ? null : target, value);
            }
            else
            {
                var field = (FieldInfo)member;
                field.SetValue(field.IsStatic ? null : target, value);
            }
        }

        #endregion

        #region Paths

        class Step
        {
            public string Name;   //A property or field
            public string Key;    //An index or dictionary key
        }

        static List<Step> ParsePath(string path)
        {
            var steps = new List<Step>();
            if (string.IsNullOrWhiteSpace(path))
                return steps;

            int i = 0;
            while (i < path.Length)
            {
                char ch = path[i];
                if (ch == '.')
                {
                    i++;
                }
                else if (ch == '[')
                {
                    int end = path.IndexOf(']', i);
                    if (end < 0)
                        throw new McpException($"Path '{path}': a [ is not closed.");
                    steps.Add(new Step() { Key = path.Substring(i + 1, end - i - 1).Trim().Trim('"', '\'') });
                    i = end + 1;
                }
                else
                {
                    int end = path.IndexOfAny(new[] { '.', '[' }, i);
                    if (end < 0)
                        end = path.Length;
                    steps.Add(new Step() { Name = path.Substring(i, end - i).Trim() });
                    i = end;
                }
            }
            return steps;
        }

        /// <summary>
        /// Reads the value at a path such as "Params[2]" or "Translate.X". An empty path gives the object itself.
        /// </summary>
        public static object Resolve(object root, string path)
        {
            object current = root;
            foreach (var step in ParsePath(path))
            {
                if (current == null)
                    throw new McpException($"Path '{path}': the value before '{step.Name ?? step.Key}' is null.");
                current = Get(current, step);
            }
            return current;
        }

        static object Get(object target, Step step)
        {
            if (step.Name != null)
            {
                var member = FindMember(target.GetType(), step.Name);
                if (member == null)
                    throw new McpException($"{target.GetType().Name} has no member '{step.Name}'. Members: {MemberNames(target.GetType())}");
                return GetValue(member, target);
            }

            if (target is IDictionary dictionary)
            {
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (entry.Key?.ToString() == step.Key)
                        return entry.Value;
                }
                throw new McpException($"No entry '{step.Key}'.");
            }
            if (!int.TryParse(step.Key, out int index))
                throw new McpException($"'{step.Key}' is not an index.");
            if (target is IList list)
            {
                if (index < 0 || index >= list.Count)
                    throw new McpException($"Index {index} is outside of the {list.Count} items.");
                return list[index];
            }
            if (target is IEnumerable enumerable)
            {
                int i = 0;
                foreach (var item in enumerable)
                {
                    if (i++ == index)
                        return item;
                }
                throw new McpException($"Index {index} is outside of the {i} items.");
            }
            throw new McpException($"{target.GetType().Name} has no items.");
        }

        static string MemberNames(Type type)
        {
            return string.Join(", ", GetMembers(type).Select(x => x.Name).Distinct().Take(80));
        }

        /// <summary>
        /// Writes the value at a path. Values inside structs (a vector in a property) are written back up the path.
        /// </summary>
        public static void Assign(object root, string path, JToken value)
        {
            var steps = ParsePath(path);
            if (steps.Count == 0)
                throw new McpException("The path of the value to write is empty.");
            if (root == null)
                throw new McpException("There is no object to write to.");
            AssignStep(root, steps, 0, value, path);
        }

        static object AssignStep(object target, List<Step> steps, int index, JToken value, string path)
        {
            var step = steps[index];
            if (index == steps.Count - 1)
            {
                Set(target, step, value);
                return target;
            }

            object child = Get(target, step);
            if (child == null)
                throw new McpException($"Path '{path}': '{step.Name ?? step.Key}' is null.");

            object changed = AssignStep(child, steps, index + 1, value, path);
            if (child.GetType().IsValueType)
                SetRaw(target, step, changed);
            return target;
        }

        static void Set(object target, Step step, JToken value)
        {
            Type type;
            if (step.Name != null)
            {
                var member = FindMember(target.GetType(), step.Name);
                if (member == null)
                    throw new McpException($"{target.GetType().Name} has no member '{step.Name}'. Members: {MemberNames(target.GetType())}");
                type = MemberType(member);
            }
            else
                type = ItemType(target);

            SetRaw(target, step, Convert(value, type));
        }

        static void SetRaw(object target, Step step, object value)
        {
            if (step.Name != null)
            {
                SetValue(FindMember(target.GetType(), step.Name), target, value);
                return;
            }
            if (target is IDictionary dictionary)
            {
                object key = step.Key;
                var keyType = target.GetType().GetInterfaces()
                    .FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IDictionary<,>))?.GetGenericArguments()[0];
                if (keyType != null && keyType != typeof(string))
                    key = System.Convert.ChangeType(step.Key, keyType);
                dictionary[key] = value;
                return;
            }
            if (!int.TryParse(step.Key, out int index) || !(target is IList list))
                throw new McpException($"'{step.Key}' cannot be written in {target.GetType().Name}.");
            if (index < 0 || index >= list.Count)
                throw new McpException($"Index {index} is outside of the {list.Count} items.");
            list[index] = value;
        }

        static Type ItemType(object collection)
        {
            Type type = collection.GetType();
            if (type.IsArray)
                return type.GetElementType();
            foreach (var iface in type.GetInterfaces())
            {
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IDictionary<,>))
                    return iface.GetGenericArguments()[1];
            }
            foreach (var iface in type.GetInterfaces())
            {
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IList<>))
                    return iface.GetGenericArguments()[0];
            }
            return typeof(object);
        }

        /// <summary>
        /// Converts a JSON value to the type of the member it is written to.
        /// </summary>
        public static object Convert(JToken value, Type type)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                if (type.IsValueType && Nullable.GetUnderlyingType(type) == null)
                    throw new McpException($"A {type.Name} cannot be null.");
                return null;
            }

            Type target = Nullable.GetUnderlyingType(type) ?? type;

            //A reference to the object of another node, for links between objects, paths and areas.
            if (value is JObject reference && reference["node"] != null && !target.IsPrimitive && target != typeof(string))
            {
                object tag = ResolveNodeTag?.Invoke((string)reference["node"]);
                if (tag != null && !target.IsInstanceOfType(tag))
                    throw new McpException($"The node holds a {tag.GetType().Name}, but a {target.Name} is needed.");
                return tag;
            }

            if (target.IsEnum)
            {
                if (value.Type == JTokenType.Integer)
                    return Enum.ToObject(target, (long)value);
                try
                {
                    return Enum.Parse(target, value.ToString(), true);
                }
                catch
                {
                    throw new McpException($"'{value}' is not a {target.Name}. Values: {string.Join(", ", Enum.GetNames(target))}");
                }
            }

            if (value is JArray array)
            {
                float[] v = null;
                if (target.Name.Contains("Vector") || target.Name == "Quaternion")
                    v = array.Select(x => (float)x).ToArray();

                if (target == typeof(OpenTK.Vector2)) return new OpenTK.Vector2(v[0], v[1]);
                if (target == typeof(OpenTK.Vector3)) return new OpenTK.Vector3(v[0], v[1], v[2]);
                if (target == typeof(OpenTK.Vector4)) return new OpenTK.Vector4(v[0], v[1], v[2], v[3]);
                if (target == typeof(OpenTK.Quaternion)) return new OpenTK.Quaternion(v[0], v[1], v[2], v[3]);
                if (target == typeof(System.Numerics.Vector2)) return new System.Numerics.Vector2(v[0], v[1]);
                if (target == typeof(System.Numerics.Vector3)) return new System.Numerics.Vector3(v[0], v[1], v[2]);
                if (target == typeof(System.Numerics.Vector4)) return new System.Numerics.Vector4(v[0], v[1], v[2], v[3]);

                if (v != null)
                {
                    //Vector types of the file libraries: a constructor with one float per component.
                    var constructor = target.GetConstructors().FirstOrDefault(x =>
                        x.GetParameters().Length == v.Length && x.GetParameters().All(p => p.ParameterType == typeof(float)));
                    if (constructor != null)
                        return constructor.Invoke(v.Cast<object>().ToArray());

                    object instance = Activator.CreateInstance(target);
                    string[] names = { "X", "Y", "Z", "W" };
                    for (int i = 0; i < v.Length && i < names.Length; i++)
                    {
                        var member = FindMember(target, names[i]);
                        if (member != null)
                            SetValue(member, instance, v[i]);
                    }
                    return instance;
                }
            }

            try
            {
                return value.ToObject(target);
            }
            catch (Exception ex)
            {
                throw new McpException($"The value {value.ToString(Newtonsoft.Json.Formatting.None)} cannot be written as {target.Name}: {ex.Message}");
            }
        }

        #endregion
    }
}
