using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace D365.OnPrem.McpServer.Plugins
{
    public sealed class DiscoveredType
    {
        public string FullName { get; set; }
        /// <summary>"Plugin" (IPlugin) or "WorkflowActivity" (CodeActivity).</summary>
        public string Kind { get; set; }
    }

    /// <summary>
    /// Finds plugin and custom workflow activity classes by reading the DLL's metadata, without loading it
    /// (so an updated DLL with the same identity is never served from a cache). Follows base classes inside the
    /// same assembly, e.g. MyPlugin : PluginBase : IPlugin.
    /// </summary>
    public static class PluginInspector
    {
        public static IList<DiscoveredType> FindTypes(byte[] dll)
        {
            using (var pe = new PEReader(new MemoryStream(dll)))
            {
                if (!pe.HasMetadata) throw new ArgumentException("The file is not a .NET assembly.");
                var md = pe.GetMetadataReader();
                var memo = new Dictionary<TypeDefinitionHandle, string>();
                var result = new List<DiscoveredType>();
                foreach (var h in md.TypeDefinitions)
                {
                    var td = md.GetTypeDefinition(h);
                    var attrs = td.Attributes;
                    var isPublic = (attrs & System.Reflection.TypeAttributes.VisibilityMask) == System.Reflection.TypeAttributes.Public;
                    var isAbstract = (attrs & System.Reflection.TypeAttributes.Abstract) != 0;
                    var isInterface = (attrs & System.Reflection.TypeAttributes.Interface) != 0;
                    if (!isPublic || isAbstract || isInterface) continue;
                    var kind = Classify(md, h, memo, 0);
                    if (kind != null) result.Add(new DiscoveredType { FullName = FullName(md, td), Kind = kind });
                }
                return result.OrderBy(t => t.FullName).ToList();
            }
        }

        private static string Classify(MetadataReader md, TypeDefinitionHandle h, Dictionary<TypeDefinitionHandle, string> memo, int depth)
        {
            if (memo.TryGetValue(h, out var cached)) return cached;
            if (depth > 20) return null;
            memo[h] = null;
            var td = md.GetTypeDefinition(h);
            string kind = null;

            foreach (var ih in td.GetInterfaceImplementations())
            {
                var iface = md.GetInterfaceImplementation(ih).Interface;
                if (NameOf(md, iface) == "Microsoft.Xrm.Sdk.IPlugin") { kind = "Plugin"; break; }
            }
            if (kind == null && !td.BaseType.IsNil)
            {
                var baseName = NameOf(md, td.BaseType);
                if (baseName == "System.Activities.CodeActivity" || baseName == "System.Activities.CodeActivity`1") kind = "WorkflowActivity";
                else if (td.BaseType.Kind == HandleKind.TypeDefinition) kind = Classify(md, (TypeDefinitionHandle)td.BaseType, memo, depth + 1);
            }
            memo[h] = kind;
            return kind;
        }

        private static string NameOf(MetadataReader md, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeReference:
                    var tr = md.GetTypeReference((TypeReferenceHandle)handle);
                    return md.GetString(tr.Namespace) + "." + md.GetString(tr.Name);
                case HandleKind.TypeDefinition:
                    return FullName(md, md.GetTypeDefinition((TypeDefinitionHandle)handle));
                case HandleKind.TypeSpecification:
                    // Generic base such as CodeActivity<T>: read the generic type it instantiates.
                    var spec = md.GetTypeSpecification((TypeSpecificationHandle)handle);
                    var blob = md.GetBlobReader(spec.Signature);
                    if (blob.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance)
                    {
                        blob.ReadSignatureTypeCode();
                        return NameOf(md, blob.ReadTypeHandle());
                    }
                    return null;
                default:
                    return null;
            }
        }

        private static string FullName(MetadataReader md, TypeDefinition td)
        {
            var name = md.GetString(td.Name);
            if (td.GetDeclaringType().IsNil)
            {
                var ns = md.GetString(td.Namespace);
                return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            }
            return FullName(md, md.GetTypeDefinition(td.GetDeclaringType())) + "+" + name;
        }
    }
}
