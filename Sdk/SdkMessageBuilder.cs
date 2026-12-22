using System;
using System.Linq;
using System.Reflection;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Sdk
{
    /// <summary>Builds OrganizationRequest instances (typed SDK messages or custom messages/actions) from JSON.</summary>
    public static class SdkMessageBuilder
    {
        private static readonly string[] ReadOnlyPrefixes =
        {
            "Retrieve", "Get", "Validate", "WhoAmI", "Is", "CanBeReferenced", "CanBeReferencing", "CanManyToMany", "Export", "Download", "Search", "Format",
            "FetchXmlToQueryExpression", "QueryExpressionToFetchXml", "QuerySchedule", "QueryMultipleSchedules",
            "LocalTimeFromUtcTime", "UtcTimeFromLocalTime", "ExpandCalendar", "FindParent", "FullTextSearch", "InitializeFrom",
            "ExecuteFetch", "ExecuteByIdSavedQuery", "ExecuteByIdUserQuery", "CheckIncomingEmail", "CheckPromoteEmail"
        };

        /// <summary>True when a message is known not to modify data or customizations.</summary>
        public static bool IsReadOnlyMessage(string messageName)
        {
            if (string.IsNullOrEmpty(messageName)) return false;
            if (messageName.StartsWith("InitializeFileBlocksUpload", StringComparison.OrdinalIgnoreCase) ||
                messageName.StartsWith("InitializeAnnotationBlocksUpload", StringComparison.OrdinalIgnoreCase) ||
                messageName.StartsWith("InitializeAttachmentBlocksUpload", StringComparison.OrdinalIgnoreCase))
                return false;
            if (messageName.StartsWith("Initialize", StringComparison.OrdinalIgnoreCase) &&
                messageName.IndexOf("Download", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return ReadOnlyPrefixes.Any(p => messageName.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Builds a request by message name ("CreateAttribute", "CreateAttributeRequest", or a custom action name).</summary>
        public static OrganizationRequest Build(SdkJson json, string messageName, JObject parameters)
        {
            if (string.IsNullOrWhiteSpace(messageName)) throw new ArgumentException("Message name is required.");
            parameters = parameters ?? new JObject();
            var type = SdkCatalog.FindRequest(messageName);

            if (type == null)
            {
                // Custom action / message not represented in the SDK assemblies.
                var generic = new OrganizationRequest(messageName.Trim());
                foreach (var p in parameters.Properties())
                    generic.Parameters[p.Name] = json.Loose(p.Value);
                return generic;
            }

            var request = (OrganizationRequest)Activator.CreateInstance(type);
            var props = SdkCatalog.RequestParameters(type).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var p in parameters.Properties())
            {
                if (p.Name == "$type") continue;
                if (props.TryGetValue(p.Name, out var pi) && pi.GetSetMethod() != null)
                {
                    try
                    {
                        pi.SetValue(request, json.ToObject(p.Value, pi.PropertyType));
                    }
                    catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is InvalidCastException || ex is TargetInvocationException || ex is ArgumentException)
                    {
                        var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                        throw new ArgumentException(
                            $"Invalid value for parameter '{pi.Name}' ({SdkCatalog.FriendlyName(pi.PropertyType)}) of {type.Name}: {inner.Message}" +
                            (SdkCatalog.InputHint(Nullable.GetUnderlyingType(pi.PropertyType) ?? pi.PropertyType) is string hint ? " Expected: " + hint : string.Empty), inner);
                    }
                }
                else
                {
                    // Optional parameters not surfaced as typed properties (SolutionUniqueName, tag, BypassCustomPluginExecution, ...).
                    request.Parameters[p.Name] = json.Loose(p.Value);
                }
            }
            return request;
        }

        /// <summary>Builds from {"RequestName":"...","Parameters":{...}} or {"RequestName":"...", ...flat parameters}.</summary>
        public static OrganizationRequest BuildFromEnvelope(SdkJson json, JObject envelope)
        {
            var name = SdkJson.GetString(envelope, "RequestName", "Message", "MessageName");
            if (name == null) throw new JsonSerializationException("An OrganizationRequest requires \"$type\" or \"RequestName\".");
            if (SdkJson.Get(envelope, "Parameters") is JObject parameters) return Build(json, name, parameters);
            var flat = (JObject)envelope.DeepClone();
            foreach (var key in new[] { "RequestName", "Message", "MessageName", "RequestId" })
            {
                var prop = flat.Properties().FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
                prop?.Remove();
            }
            return Build(json, name, flat);
        }
    }
}
