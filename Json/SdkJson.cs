using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Sdk;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace D365.OnPrem.McpServer.Json
{
    /// <summary>
    /// Bridges loose JSON (from the LLM) and Dynamics 365 SDK types in both directions.
    /// </summary>
    public sealed class SdkJson
    {
        private readonly CrmConnection _active;
        private CrmConnection _conn => CrmConnection.Scoped ?? _active;
        private readonly Lazy<JsonSerializer> _input;
        private readonly Lazy<JsonSerializer> _output;

        public SdkJson(CrmConnection conn)
        {
            _active = conn;
            _input = new Lazy<JsonSerializer>(() => JsonSerializer.Create(CreateSettings(forOutput: false)));
            _output = new Lazy<JsonSerializer>(() => JsonSerializer.Create(CreateSettings(forOutput: true)));
        }

        public CrmConnection Connection => _conn;
        public JsonSerializer Input => _input.Value;
        public JsonSerializer Output => _output.Value;

        /// <summary>Max bytes inlined as base64 in output; larger payloads are written to a file.</summary>
        public int InlineBinaryLimit { get; set; } = 2048;

        private JsonSerializerSettings CreateSettings(bool forOutput)
        {
            var s = new JsonSerializerSettings
            {
                ContractResolver = new SdkContractResolver(forOutput),
                NullValueHandling = forOutput ? NullValueHandling.Ignore : NullValueHandling.Include,
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                DateParseHandling = DateParseHandling.None,
                MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
                TypeNameHandling = TypeNameHandling.None,
                Formatting = Formatting.None,
                Error = forOutput ? (EventHandler<Newtonsoft.Json.Serialization.ErrorEventArgs>)((o, e) => e.ErrorContext.Handled = true) : null
            };
            s.Converters.Add(new StringEnumConverter());
            s.Converters.Add(new LabelConverter(this));
            s.Converters.Add(new ManagedPropertyConverter());
            s.Converters.Add(new EntityReferenceConverter());
            s.Converters.Add(new OptionSetValueConverter());
            s.Converters.Add(new OptionSetValueCollectionConverter());
            s.Converters.Add(new MoneyConverter());
            s.Converters.Add(new AliasedValueConverter());
            s.Converters.Add(new ColumnSetConverter());
            s.Converters.Add(new EntityConverter(this));
            s.Converters.Add(new EntityCollectionConverter(this));
            s.Converters.Add(new EntityReferenceCollectionConverter());
            s.Converters.Add(new RelationshipConverter());
            s.Converters.Add(new KeyedDataCollectionConverter(this));
            s.Converters.Add(new ByteArrayConverter(this));
            s.Converters.Add(new OrganizationResponseConverter());
            s.Converters.Add(new PolymorphicConverter(this));
            s.Converters.Add(new LooseObjectConverter(this));
            return s;
        }

        // ---------- Public helpers ----------

        public string Serialize(object value)
        {
            if (value == null) return "null";
            if (value is string s) return s;
            var sw = new StringWriter(CultureInfo.InvariantCulture);
            using (var w = new JsonTextWriter(sw) { Formatting = Formatting.None })
                Output.Serialize(w, value);
            return sw.ToString();
        }

        public JToken ToJToken(object value) => value == null ? JValue.CreateNull() : JToken.FromObject(value, Output);

        public object ToObject(JToken token, Type type)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
                return type.IsValueType && Nullable.GetUnderlyingType(type) == null ? Activator.CreateInstance(type) : null;
            if (type == typeof(object)) return Loose(token);
            return token.ToObject(type, Input);
        }

        public T ToObject<T>(JToken token) => (T)ToObject(token, typeof(T));

        public void Populate(JObject source, object target)
        {
            using (var reader = source.CreateReader())
                Input.Populate(reader, target);
        }

        public static JToken Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
                return JToken.ReadFrom(reader);
        }

        public static JToken Get(JObject o, params string[] names)
        {
            if (o == null) return null;
            foreach (var n in names)
            {
                var p = o.Properties().FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
                if (p != null) return p.Value;
            }
            return null;
        }

        public static string GetString(JObject o, params string[] names)
        {
            var t = Get(o, names);
            return t == null || t.Type == JTokenType.Null ? null : t.ToString();
        }

        public int LanguageCode => _conn?.LanguageCode ?? 1033;

        public Label MakeLabel(string text, IDictionary<int, string> localized = null)
        {
            var label = new Label();
            if (text != null) label.LocalizedLabels.Add(new LocalizedLabel(text, LanguageCode));
            if (localized != null)
            {
                foreach (var kv in localized)
                {
                    var existing = label.LocalizedLabels.FirstOrDefault(l => l.LanguageCode == kv.Key);
                    if (existing != null) existing.Label = kv.Value;
                    else label.LocalizedLabels.Add(new LocalizedLabel(kv.Value, kv.Key));
                }
            }
            return label;
        }

        /// <summary>Converts a JSON token to the most natural SDK-serializable CLR value.</summary>
        public object Loose(JToken token)
        {
            if (token == null) return null;
            switch (token.Type)
            {
                case JTokenType.Null:
                case JTokenType.Undefined:
                    return null;
                case JTokenType.Boolean:
                    return token.Value<bool>();
                case JTokenType.Integer:
                    var l = token.Value<long>();
                    return l >= int.MinValue && l <= int.MaxValue ? (object)(int)l : l;
                case JTokenType.Float:
                    return token.Value<decimal>();
                case JTokenType.Guid:
                    return token.Value<Guid>();
                case JTokenType.Date:
                    return token.Value<DateTime>();
                case JTokenType.String:
                    return token.Value<string>();
                case JTokenType.Array:
                    return LooseArray((JArray)token);
                case JTokenType.Object:
                    return LooseObject((JObject)token);
                default:
                    return token.ToString();
            }
        }

        private object LooseArray(JArray arr)
        {
            if (arr.Count == 0) return new string[0];
            if (arr.All(t => t.Type == JTokenType.String))
            {
                var strings = arr.Select(t => t.Value<string>()).ToArray();
                return strings.All(x => Guid.TryParse(x, out _)) ? (object)strings.Select(Guid.Parse).ToArray() : strings;
            }
            if (arr.All(t => t.Type == JTokenType.Integer)) return arr.Select(t => t.Value<int>()).ToArray();
            if (arr.All(t => t is JObject jo && Get(jo, "Attributes") != null)) return ToObject<EntityCollection>(arr);
            if (arr.All(t => t is JObject jo && Get(jo, "LogicalName") != null && Get(jo, "Id") != null))
                return new EntityReferenceCollection(arr.Select(ToObject<EntityReference>).ToList());
            if (arr.All(t => t is JObject jo && (Get(jo, "$type") != null || Get(jo, "RequestName") != null)))
            {
                var items = arr.Select(Loose).ToArray();
                if (items.All(i => i is OrganizationRequest))
                {
                    var coll = new OrganizationRequestCollection();
                    coll.AddRange(items.Cast<OrganizationRequest>());
                    return coll;
                }
                return items;
            }
            return arr.Select(Loose).ToArray();
        }

        private object LooseObject(JObject o)
        {
            var typeName = GetString(o, "$type");
            if (typeName != null)
            {
                var type = SdkCatalog.FindType(typeName) ?? SdkCatalog.FindRequest(typeName);
                if (type == null) throw new JsonSerializationException($"Unknown $type '{typeName}'.");
                var copy = (JObject)o.DeepClone();
                copy.Remove("$type");
                var value = Get(copy, "Value");
                if ((type.IsPrimitive || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid) || type == typeof(DateTime) || type.IsArray) && value != null)
                    return value.ToObject(type, Input);
                if (typeof(OrganizationRequest).IsAssignableFrom(type))
                    return SdkMessageBuilder.Build(this, typeName, copy);
                return copy.ToObject(type, Input);
            }

            if (Get(o, "RequestName") != null) return SdkMessageBuilder.BuildFromEnvelope(this, o);
            if (Get(o, "LogicalName") != null && Get(o, "Attributes") != null) return ToObject<Entity>(o);
            if (Get(o, "LogicalName") != null && (Get(o, "Id") != null || Get(o, "KeyAttributes") != null)) return ToObject<EntityReference>(o);
            if (Get(o, "$file") != null) return ToObject<byte[]>(o);
            throw new JsonSerializationException(
                "Cannot infer the SDK type for object " + o.ToString(Formatting.None) +
                ". Add a \"$type\" property (e.g. \"OptionSetValue\", \"Money\", \"EntityReference\", \"Entity\", \"decimal\", \"double\").");
        }

        public object CoerceAttribute(JToken token, AttributeMetadata meta)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (meta == null || token is JObject jo && Get(jo, "$type") != null) return Loose(token);
            try
            {
                switch (meta.AttributeType)
                {
                    case AttributeTypeCode.String:
                    case AttributeTypeCode.Memo:
                    case AttributeTypeCode.EntityName:
                        return token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Formatting.None);
                    case AttributeTypeCode.Integer:
                        return token.ToObject<int>();
                    case AttributeTypeCode.BigInt:
                        return token.ToObject<long>();
                    case AttributeTypeCode.Decimal:
                        return token.ToObject<decimal>();
                    case AttributeTypeCode.Double:
                        return token.ToObject<double>();
                    case AttributeTypeCode.Money:
                        return ToObject<Money>(token);
                    case AttributeTypeCode.Boolean:
                        if (token.Type == JTokenType.Integer) return token.Value<int>() != 0;
                        return token.ToObject<bool>();
                    case AttributeTypeCode.DateTime:
                        return token.Type == JTokenType.String
                            ? DateTime.Parse(token.Value<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                            : token.ToObject<DateTime>();
                    case AttributeTypeCode.Picklist:
                    case AttributeTypeCode.State:
                    case AttributeTypeCode.Status:
                        return ToObject<OptionSetValue>(token);
                    case AttributeTypeCode.Uniqueidentifier:
                        return token.ToObject<Guid>();
                    case AttributeTypeCode.Lookup:
                    case AttributeTypeCode.Customer:
                    case AttributeTypeCode.Owner:
                        return ToEntityReference(token, (meta as LookupAttributeMetadata)?.Targets);
                    case AttributeTypeCode.PartyList:
                        return ToPartyList(token);
                    case AttributeTypeCode.Virtual:
                        if (meta is MultiSelectPicklistAttributeMetadata) return ToObject<OptionSetValueCollection>(token);
                        if (meta is ImageAttributeMetadata) return ToObject<byte[]>(token);
                        return Loose(token);
                    default:
                        return Loose(token);
                }
            }
            catch (Exception ex) when (!(ex is JsonSerializationException))
            {
                throw new JsonSerializationException($"Invalid value for attribute '{meta.LogicalName}' ({meta.AttributeType}): {token.ToString(Formatting.None)}. {ex.Message}", ex);
            }
        }

        private EntityReference ToEntityReference(JToken token, string[] targets)
        {
            if (token.Type == JTokenType.String && Guid.TryParse(token.Value<string>(), out var id))
            {
                if (targets != null && targets.Length == 1) return new EntityReference(targets[0], id);
                throw new JsonSerializationException("Lookup value is a bare GUID but the lookup has multiple targets (" +
                                                     string.Join(", ", targets ?? new string[0]) + "). Use \"entity:guid\" or {\"LogicalName\",\"Id\"}.");
            }
            return ToObject<EntityReference>(token);
        }

        private EntityCollection ToPartyList(JToken token)
        {
            var arr = token as JArray ?? new JArray(token);
            var coll = new EntityCollection { EntityName = "activityparty" };
            foreach (var item in arr)
            {
                var party = new Entity("activityparty");
                if (item is JObject o && (Get(o, "partyid") != null || Get(o, "addressused") != null))
                {
                    var pid = Get(o, "partyid");
                    if (pid != null) party["partyid"] = ToObject<EntityReference>(pid);
                    var addr = GetString(o, "addressused");
                    if (addr != null) party["addressused"] = addr;
                }
                else if (item.Type == JTokenType.String && item.Value<string>().Contains("@"))
                {
                    party["addressused"] = item.Value<string>();
                }
                else
                {
                    party["partyid"] = ToObject<EntityReference>(item);
                }
                coll.Entities.Add(party);
            }
            return coll;
        }

        public string SaveBinary(byte[] bytes, string fileName = null)
        {
            var dir = _conn?.OutputDirectory ?? Path.GetTempPath();
            var path = Path.Combine(dir, fileName ?? $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        // ---------- Contract resolver ----------

        private sealed class SdkContractResolver : DefaultContractResolver
        {
            private readonly bool _forOutput;
            public SdkContractResolver(bool forOutput) { _forOutput = forOutput; }

            protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization)
            {
                var props = (SdkCatalog.Assemblies.Contains(type.Assembly) ? CreatePublicPropertyContracts(type) : base.CreateProperties(type, memberSerialization))
                    .Where(p => p.PropertyName != "ExtensionData"
                                && p.PropertyType != typeof(System.Runtime.Serialization.ExtensionDataObject)
                                && !(p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(Lazy<>)))
                    .ToList();

                if (_forOutput)
                {
                    props.RemoveAll(p => p.PropertyName == "HasChanged");
                    if (IsPolymorphicMetadata(type))
                    {
                        props.Insert(0, new JsonProperty
                        {
                            PropertyName = "$type",
                            PropertyType = typeof(string),
                            DeclaringType = type,
                            Readable = true,
                            Writable = false,
                            ValueProvider = new ConstValueProvider(type.Name)
                        });
                    }
                }
                return props;
            }

            /// <summary>SDK types are [DataContract]s; use their public properties (by CLR name) instead of DataMember fields.</summary>
            private IList<JsonProperty> CreatePublicPropertyContracts(Type type)
            {
                var result = new List<JsonProperty>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                {
                    foreach (var pi in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (pi.GetIndexParameters().Length > 0 || pi.GetGetMethod() == null || !seen.Add(pi.Name)) continue;
                        var jp = base.CreateProperty(pi, MemberSerialization.OptOut);
                        jp.PropertyName = pi.Name;
                        jp.Ignored = false;
                        jp.Readable = true;
                        // Internal/private setters are allowed on input so metadata objects can be fully populated.
                        jp.Writable = !_forOutput && pi.GetSetMethod(true) != null;
                        jp.Order = null;
                        result.Add(jp);
                    }
                }
                return result;
            }

            private static bool IsPolymorphicMetadata(Type t) =>
                typeof(AttributeMetadata).IsAssignableFrom(t) || typeof(RelationshipMetadataBase).IsAssignableFrom(t) ||
                typeof(OptionSetMetadataBase).IsAssignableFrom(t);

            private sealed class ConstValueProvider : IValueProvider
            {
                private readonly object _value;
                public ConstValueProvider(object value) { _value = value; }
                public void SetValue(object target, object value) { }
                public object GetValue(object target) => _value;
            }
        }

        // ---------- Converters ----------

        private sealed class LabelConverter : JsonConverter
        {
            private readonly SdkJson _owner;
            public LabelConverter(SdkJson owner) { _owner = owner; }
            public override bool CanConvert(Type objectType) => objectType == typeof(Label);

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                if (token.Type == JTokenType.String) return _owner.MakeLabel(token.Value<string>());
                var o = (JObject)token;
                string text = GetString(o, "Text", "Label");
                var localized = new Dictionary<int, string>();
                if (Get(o, "Labels") is JObject labels)
                    foreach (var p in labels.Properties()) localized[int.Parse(p.Name, CultureInfo.InvariantCulture)] = p.Value.ToString();
                if (Get(o, "LocalizedLabels") is JArray arr)
                    foreach (var l in arr.OfType<JObject>()) localized[Get(l, "LanguageCode").Value<int>()] = GetString(l, "Label");
                if (Get(o, "UserLocalizedLabel") is JObject ul && text == null && localized.Count == 0) text = GetString(ul, "Label");
                return _owner.MakeLabel(localized.ContainsKey(_owner.LanguageCode) ? null : text, localized);
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                var label = (Label)value;
                var text = label.UserLocalizedLabel?.Label ?? label.LocalizedLabels.FirstOrDefault()?.Label;
                if (label.LocalizedLabels.Count <= 1)
                {
                    if (text == null) writer.WriteNull(); else writer.WriteValue(text);
                    return;
                }
                writer.WriteStartObject();
                writer.WritePropertyName("Text");
                writer.WriteValue(text);
                writer.WritePropertyName("Labels");
                writer.WriteStartObject();
                foreach (var l in label.LocalizedLabels)
                {
                    writer.WritePropertyName(l.LanguageCode.ToString(CultureInfo.InvariantCulture));
                    writer.WriteValue(l.Label);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
        }

        private sealed class ManagedPropertyConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(BooleanManagedProperty) || t == typeof(AttributeRequiredLevelManagedProperty);

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                JToken value = token;
                bool? canBeChanged = null;
                if (token is JObject o)
                {
                    value = Get(o, "Value");
                    var cbc = Get(o, "CanBeChanged");
                    if (cbc != null) canBeChanged = cbc.Value<bool>();
                }
                if (objectType == typeof(BooleanManagedProperty))
                {
                    var bmp = new BooleanManagedProperty(value.Value<bool>());
                    if (canBeChanged.HasValue) bmp.CanBeChanged = canBeChanged.Value;
                    return bmp;
                }
                var level = value.Type == JTokenType.Integer
                    ? (AttributeRequiredLevel)value.Value<int>()
                    : (AttributeRequiredLevel)Enum.Parse(typeof(AttributeRequiredLevel), value.Value<string>(), true);
                var rl = new AttributeRequiredLevelManagedProperty(level);
                if (canBeChanged.HasValue) rl.CanBeChanged = canBeChanged.Value;
                return rl;
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                if (value is BooleanManagedProperty b) writer.WriteValue(b.Value);
                else writer.WriteValue(((AttributeRequiredLevelManagedProperty)value).Value.ToString());
            }
        }

        private sealed class EntityReferenceConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(EntityReference);

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                if (token.Type == JTokenType.String)
                {
                    var s = token.Value<string>();
                    var idx = s.LastIndexOf(':');
                    if (idx > 0 && Guid.TryParse(s.Substring(idx + 1), out var gid)) return new EntityReference(s.Substring(0, idx).Trim(), gid);
                    throw new JsonSerializationException($"Invalid EntityReference '{s}'. Use \"logicalname:guid\" or {{\"LogicalName\",\"Id\"}}.");
                }
                var o = (JObject)token;
                var er = new EntityReference { LogicalName = GetString(o, "LogicalName", "EntityName", "logicalname") };
                var id = GetString(o, "Id");
                if (id != null) er.Id = Guid.Parse(id);
                var name = GetString(o, "Name");
                if (name != null) er.Name = name;
                if (Get(o, "KeyAttributes") is JObject keys)
                    foreach (var p in keys.Properties()) er.KeyAttributes[p.Name] = p.Value.ToObject<object>();
                return er;
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                var er = (EntityReference)value;
                writer.WriteStartObject();
                writer.WritePropertyName("LogicalName"); writer.WriteValue(er.LogicalName);
                writer.WritePropertyName("Id"); writer.WriteValue(er.Id);
                if (!string.IsNullOrEmpty(er.Name)) { writer.WritePropertyName("Name"); writer.WriteValue(er.Name); }
                writer.WriteEndObject();
            }
        }

        private sealed class OptionSetValueConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(OptionSetValue);
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                return new OptionSetValue((token is JObject o ? Get(o, "Value") : token).Value<int>());
            }
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => writer.WriteValue(((OptionSetValue)value).Value);
        }

        private sealed class OptionSetValueCollectionConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(OptionSetValueCollection);
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                var arr = token as JArray ?? new JArray(token);
                return new OptionSetValueCollection(arr.Select(t => new OptionSetValue((t is JObject o ? Get(o, "Value") : t).Value<int>())).ToList());
            }
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                writer.WriteStartArray();
                foreach (var v in (OptionSetValueCollection)value) writer.WriteValue(v.Value);
                writer.WriteEndArray();
            }
        }

        private sealed class MoneyConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(Money);
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                return new Money((token is JObject o ? Get(o, "Value") : token).Value<decimal>());
            }
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => writer.WriteValue(((Money)value).Value);
        }

        private sealed class AliasedValueConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(AliasedValue);
            public override bool CanRead => false;
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer) => throw new NotSupportedException();
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => serializer.Serialize(writer, ((AliasedValue)value).Value);
        }

        private sealed class ColumnSetConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(ColumnSet);
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                switch (token.Type)
                {
                    case JTokenType.Null: return null;
                    case JTokenType.Boolean: return new ColumnSet(token.Value<bool>());
                    case JTokenType.String:
                        var s = token.Value<string>();
                        return s == "*" || s.Equals("all", StringComparison.OrdinalIgnoreCase)
                            ? new ColumnSet(true)
                            : new ColumnSet(s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim()).ToArray());
                    case JTokenType.Array:
                        return new ColumnSet(token.Select(t => t.Value<string>()).ToArray());
                    default:
                        var o = (JObject)token;
                        if (Get(o, "AllColumns")?.Value<bool>() == true) return new ColumnSet(true);
                        return new ColumnSet((Get(o, "Columns") ?? new JArray()).Select(t => t.Value<string>()).ToArray());
                }
            }
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                var cs = (ColumnSet)value;
                if (cs.AllColumns) { writer.WriteValue(true); return; }
                writer.WriteStartArray();
                foreach (var c in cs.Columns) writer.WriteValue(c);
                writer.WriteEndArray();
            }
        }

        private sealed class EntityConverter : JsonConverter
        {
            private static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "$type", "LogicalName", "Id", "Attributes", "KeyAttributes", "FormattedValues", "EntityState", "RowVersion" };

            private readonly SdkJson _owner;
            public EntityConverter(SdkJson owner) { _owner = owner; }
            public override bool CanConvert(Type t) => t == typeof(Entity);

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                var o = (JObject)token;
                var logicalName = GetString(o, "LogicalName", "EntityName");
                if (string.IsNullOrEmpty(logicalName)) throw new JsonSerializationException("Entity requires 'LogicalName'.");
                var entity = new Entity(logicalName.ToLowerInvariant());
                var id = GetString(o, "Id");
                if (!string.IsNullOrEmpty(id)) entity.Id = Guid.Parse(id);
                var rowVersion = GetString(o, "RowVersion");
                if (rowVersion != null) entity.RowVersion = rowVersion;

                var meta = _owner._conn?.TryGetEntityMetadata(entity.LogicalName);
                IEnumerable<JProperty> attrs = Get(o, "Attributes") is JObject a
                    ? a.Properties()
                    : o.Properties().Where(p => !Reserved.Contains(p.Name));
                foreach (var p in attrs)
                {
                    var name = p.Name.ToLowerInvariant();
                    var am = meta?.Attributes?.FirstOrDefault(x => x.LogicalName == name);
                    entity[name] = _owner.CoerceAttribute(p.Value, am);
                }
                if (Get(o, "KeyAttributes") is JObject keys)
                {
                    foreach (var p in keys.Properties())
                    {
                        var am = meta?.Attributes?.FirstOrDefault(x => x.LogicalName == p.Name.ToLowerInvariant());
                        entity.KeyAttributes[p.Name.ToLowerInvariant()] = _owner.CoerceAttribute(p.Value, am);
                    }
                }
                return entity;
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                var e = (Entity)value;
                writer.WriteStartObject();
                writer.WritePropertyName("LogicalName"); writer.WriteValue(e.LogicalName);
                if (e.Id != Guid.Empty) { writer.WritePropertyName("Id"); writer.WriteValue(e.Id); }
                writer.WritePropertyName("Attributes");
                writer.WriteStartObject();
                foreach (var kv in e.Attributes.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(kv.Key);
                    serializer.Serialize(writer, kv.Value);
                }
                writer.WriteEndObject();
                if (e.FormattedValues.Count > 0)
                {
                    writer.WritePropertyName("FormattedValues");
                    writer.WriteStartObject();
                    foreach (var kv in e.FormattedValues.OrderBy(k => k.Key, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(kv.Key);
                        writer.WriteValue(kv.Value);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
        }

        private sealed class EntityCollectionConverter : JsonConverter
        {
            private readonly SdkJson _owner;
            public EntityCollectionConverter(SdkJson owner) { _owner = owner; }
            public override bool CanConvert(Type t) => t == typeof(EntityCollection);

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                var coll = new EntityCollection();
                JToken items = token;
                if (token is JObject o)
                {
                    coll.EntityName = GetString(o, "EntityName");
                    items = Get(o, "Entities") ?? new JArray();
                }
                foreach (var item in items) coll.Entities.Add(_owner.ToObject<Entity>(item));
                if (coll.EntityName == null && coll.Entities.Count > 0) coll.EntityName = coll.Entities[0].LogicalName;
                return coll;
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                var c = (EntityCollection)value;
                writer.WriteStartObject();
                if (c.EntityName != null) { writer.WritePropertyName("EntityName"); writer.WriteValue(c.EntityName); }
                writer.WritePropertyName("Count"); writer.WriteValue(c.Entities.Count);
                if (c.MoreRecords)
                {
                    writer.WritePropertyName("MoreRecords"); writer.WriteValue(true);
                    if (c.PagingCookie != null) { writer.WritePropertyName("PagingCookie"); writer.WriteValue(c.PagingCookie); }
                }
                if (c.TotalRecordCount >= 0) { writer.WritePropertyName("TotalRecordCount"); writer.WriteValue(c.TotalRecordCount); }
                writer.WritePropertyName("Entities");
                writer.WriteStartArray();
                foreach (var e in c.Entities) serializer.Serialize(writer, e);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
        }

        private sealed class EntityReferenceCollectionConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(EntityReferenceCollection);
            public override bool CanWrite => false;
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                var arr = token as JArray ?? new JArray(token);
                return new EntityReferenceCollection(arr.Select(t => t.ToObject<EntityReference>(serializer)).ToList());
            }
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => throw new NotSupportedException();
        }

        private sealed class RelationshipConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => t == typeof(Relationship);
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                if (token.Type == JTokenType.String) return new Relationship(token.Value<string>());
                var o = (JObject)token;
                var r = new Relationship(GetString(o, "SchemaName"));
                var role = GetString(o, "PrimaryEntityRole");
                if (role != null) r.PrimaryEntityRole = (EntityRole)Enum.Parse(typeof(EntityRole), role, true);
                return r;
            }
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => writer.WriteValue(((Relationship)value).SchemaName);
        }

        /// <summary>DataCollection&lt;string,T&gt; (AttributeCollection, ParameterCollection, KeyAttributeCollection, ...) as a JSON object.</summary>
        private sealed class KeyedDataCollectionConverter : JsonConverter
        {
            private readonly SdkJson _owner;
            public KeyedDataCollectionConverter(SdkJson owner) { _owner = owner; }

            public override bool CanConvert(Type t) => GetValueType(t) != null;

            private static Type GetValueType(Type t)
            {
                for (var b = t; b != null && b != typeof(object); b = b.BaseType)
                {
                    if (b.IsGenericType && b.GetGenericTypeDefinition() == typeof(DataCollection<,>))
                    {
                        var args = b.GetGenericArguments();
                        return args[0] == typeof(string) ? args[1] : null;
                    }
                }
                return null;
            }

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return existingValue;
                var target = existingValue ?? Activator.CreateInstance(objectType);
                var valueType = GetValueType(objectType);
                var indexer = objectType.GetProperty("Item", new[] { typeof(string) });
                foreach (var p in ((JObject)token).Properties())
                    indexer.SetValue(target, _owner.ToObject(p.Value, valueType), new object[] { p.Name });
                return target;
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                writer.WriteStartObject();
                foreach (var item in (IEnumerable)value)
                {
                    var t = item.GetType();
                    writer.WritePropertyName((string)t.GetProperty("Key").GetValue(item));
                    serializer.Serialize(writer, t.GetProperty("Value").GetValue(item));
                }
                writer.WriteEndObject();
            }
        }

        private sealed class ByteArrayConverter : JsonConverter
        {
            private readonly SdkJson _owner;
            public ByteArrayConverter(SdkJson owner) { _owner = owner; }
            public override bool CanConvert(Type t) => t == typeof(byte[]);

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;
                string path = null;
                if (token is JObject o) path = GetString(o, "$file", "file", "path");
                else if (token.Type == JTokenType.String)
                {
                    var s = token.Value<string>();
                    if (s.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) path = s.Substring(5);
                    else if (s.Length < 1024 && (Path.IsPathRooted(s) || s.StartsWith(".")) && File.Exists(s)) path = s;
                    else return Convert.FromBase64String(s);
                }
                if (path == null) throw new JsonSerializationException("Binary values must be base64 or {\"$file\":\"path\"}.");
                path = Environment.ExpandEnvironmentVariables(path.Trim());
                if (!File.Exists(path)) throw new JsonSerializationException($"File not found: {path}");
                return File.ReadAllBytes(path);
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                var bytes = (byte[])value;
                if (bytes.Length <= _owner.InlineBinaryLimit)
                {
                    writer.WriteValue(Convert.ToBase64String(bytes));
                    return;
                }
                var path = _owner.SaveBinary(bytes);
                writer.WriteStartObject();
                writer.WritePropertyName("$file"); writer.WriteValue(path);
                writer.WritePropertyName("Length"); writer.WriteValue(bytes.Length);
                writer.WriteEndObject();
            }
        }

        private sealed class OrganizationResponseConverter : JsonConverter
        {
            public override bool CanConvert(Type t) => typeof(OrganizationResponse).IsAssignableFrom(t);
            public override bool CanRead => false;
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer) => throw new NotSupportedException();

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                var resp = (OrganizationResponse)value;
                writer.WriteStartObject();
                writer.WritePropertyName("ResponseName"); writer.WriteValue(resp.ResponseName);
                var t = resp.GetType();
                if (t == typeof(OrganizationResponse))
                {
                    foreach (var kv in resp.Results)
                    {
                        writer.WritePropertyName(kv.Key);
                        serializer.Serialize(writer, kv.Value);
                    }
                }
                else
                {
                    foreach (var p in SdkCatalog.ResponseProperties(t))
                    {
                        object v;
                        try { v = p.GetValue(resp); } catch { continue; }
                        if (v == null) continue;
                        writer.WritePropertyName(p.Name);
                        serializer.Serialize(writer, v);
                    }
                }
                writer.WriteEndObject();
            }
        }

        /// <summary>Resolves abstract / polymorphic SDK types using "$type" or shape heuristics.</summary>
        private sealed class PolymorphicConverter : JsonConverter
        {
            private readonly SdkJson _owner;
            public PolymorphicConverter(SdkJson owner) { _owner = owner; }
            public override bool CanWrite => false;

            public override bool CanConvert(Type t) =>
                t == typeof(AttributeMetadata) || t == typeof(OrganizationRequest) ||
                (t.IsClass && t.IsAbstract && SdkCatalog.Assemblies.Contains(t.Assembly));

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => throw new NotSupportedException();

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            {
                var token = JToken.Load(reader);
                if (token.Type == JTokenType.Null) return null;

                if (token.Type == JTokenType.String && typeof(QueryBase).IsAssignableFrom(objectType))
                    return new FetchExpression(token.Value<string>());

                if (!(token is JObject o)) throw new JsonSerializationException($"Expected a JSON object for {objectType.Name}.");
                o = (JObject)o.DeepClone();

                if (objectType == typeof(OrganizationRequest) || typeof(OrganizationRequest).IsAssignableFrom(objectType))
                {
                    var rn = GetString(o, "$type");
                    if (rn != null) { o.Remove("$type"); return SdkMessageBuilder.Build(_owner, rn, o); }
                    return SdkMessageBuilder.BuildFromEnvelope(_owner, o);
                }

                Type type = null;
                var typeName = GetString(o, "$type");
                if (typeName != null)
                {
                    type = SdkCatalog.FindType(typeName);
                    if (type == null && !typeName.EndsWith("Metadata", StringComparison.OrdinalIgnoreCase))
                        type = SdkCatalog.FindType(typeName + "Metadata") ?? SdkCatalog.FindType(typeName + "AttributeMetadata");
                    o.Remove("$type");
                }
                type = type ?? Infer(objectType, o);

                if (type == null || !objectType.IsAssignableFrom(type) || type.IsAbstract)
                {
                    var subs = string.Join(", ", SdkCatalog.ConcreteSubtypes(objectType).Select(s => s.Name).Take(30));
                    throw new JsonSerializationException($"Cannot determine concrete type for {objectType.Name}. Specify \"$type\" as one of: {subs}");
                }

                if (typeof(AttributeMetadata).IsAssignableFrom(type))
                {
                    o.Remove("AttributeType");
                    o.Remove("AttributeTypeName");
                }
                if (type == typeof(FetchExpression) && Get(o, "FetchXml") == null && Get(o, "Query") is JToken q)
                    return new FetchExpression(q.Value<string>());

                var instance = Activator.CreateInstance(type);
                using (var r = o.CreateReader()) serializer.Populate(r, instance);
                return instance;
            }

            private static Type Infer(Type baseType, JObject o)
            {
                if (typeof(AttributeMetadata).IsAssignableFrom(baseType))
                {
                    var at = GetString(o, "AttributeType");
                    var atn = GetString(o, "AttributeTypeName");
                    if (atn != null)
                    {
                        if (atn.IndexOf("MultiSelect", StringComparison.OrdinalIgnoreCase) >= 0) return typeof(MultiSelectPicklistAttributeMetadata);
                        if (atn.IndexOf("Image", StringComparison.OrdinalIgnoreCase) >= 0) return typeof(ImageAttributeMetadata);
                        if (atn.IndexOf("File", StringComparison.OrdinalIgnoreCase) >= 0) return typeof(FileAttributeMetadata);
                    }
                    if (at == null) return baseType == typeof(AttributeMetadata) ? null : baseType;
                    switch (at.ToLowerInvariant())
                    {
                        case "string": return typeof(StringAttributeMetadata);
                        case "memo": return typeof(MemoAttributeMetadata);
                        case "integer": return typeof(IntegerAttributeMetadata);
                        case "bigint": return typeof(BigIntAttributeMetadata);
                        case "decimal": return typeof(DecimalAttributeMetadata);
                        case "double": return typeof(DoubleAttributeMetadata);
                        case "money": return typeof(MoneyAttributeMetadata);
                        case "boolean": return typeof(BooleanAttributeMetadata);
                        case "datetime": return typeof(DateTimeAttributeMetadata);
                        case "picklist": return typeof(PicklistAttributeMetadata);
                        case "multiselectpicklist": return typeof(MultiSelectPicklistAttributeMetadata);
                        case "state": return typeof(StateAttributeMetadata);
                        case "status": return typeof(StatusAttributeMetadata);
                        case "lookup": case "customer": case "owner": case "partylist": return typeof(LookupAttributeMetadata);
                        case "uniqueidentifier": return typeof(UniqueIdentifierAttributeMetadata);
                        case "entityname": return typeof(EntityNameAttributeMetadata);
                        case "image": return typeof(ImageAttributeMetadata);
                        case "file": return typeof(FileAttributeMetadata);
                        case "managedproperty": return typeof(ManagedPropertyAttributeMetadata);
                    }
                    return null;
                }
                if (typeof(RelationshipMetadataBase).IsAssignableFrom(baseType))
                {
                    var rt = GetString(o, "RelationshipType");
                    if (Get(o, "Entity1LogicalName") != null || Get(o, "IntersectEntityName") != null || rt == "ManyToManyRelationship")
                        return typeof(ManyToManyRelationshipMetadata);
                    if (Get(o, "ReferencedEntity") != null || Get(o, "ReferencingEntity") != null || rt == "OneToManyRelationship")
                        return typeof(OneToManyRelationshipMetadata);
                    return null;
                }
                if (typeof(OptionSetMetadataBase).IsAssignableFrom(baseType))
                    return Get(o, "TrueOption") != null || Get(o, "FalseOption") != null ? typeof(BooleanOptionSetMetadata) : typeof(OptionSetMetadata);
                if (typeof(QueryBase).IsAssignableFrom(baseType))
                {
                    if (Get(o, "FetchXml") != null || Get(o, "Query") != null) return typeof(FetchExpression);
                    if (Get(o, "Values") != null && Get(o, "Attributes") != null) return typeof(QueryByAttribute);
                    return typeof(QueryExpression);
                }
                return null;
            }
        }

        /// <summary>Handles object-typed members (e.g. ConditionExpression.Values, ParameterCollection values).</summary>
        private sealed class LooseObjectConverter : JsonConverter
        {
            private readonly SdkJson _owner;
            public LooseObjectConverter(SdkJson owner) { _owner = owner; }
            public override bool CanConvert(Type t) => t == typeof(object);
            public override bool CanWrite => false;
            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer) => _owner.Loose(JToken.Load(reader));
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => throw new NotSupportedException();
        }
    }
}
