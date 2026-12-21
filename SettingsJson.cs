using System.Reflection;
using System.Reflection.Metadata;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace DataCompressor;

/// <summary>Settings JSON with Dalamud's own settings (Objects type names, simple assembly names). Reading goes through
/// <see cref="TypeBinder"/>, which maps the type names of older settings files onto this assembly's and refuses
/// anything else. No Dalamud types here, so the tests compile this file as it is.</summary>
internal static class SettingsJson
{
    internal const string Name = "DataCompressor";

    /// <summary>The id this plugin had as a KosHome app, and as a plugin before that: the file names it imports.</summary>
    internal const string OldId = "DataCompressor";

    /// <summary>Type-name prefixes (assembly, namespace prefix) that older settings files carry, mapped onto this
    /// plugin's namespace: KosHome's DataCompressor app (there was no standalone DataCompressor before it).</summary>
    internal static readonly (string Assembly, string Prefix)[] OldNames =
    [
        ("KosHome", "KosHome.Apps.DataCompressor."),
    ];

    /// <summary>Where settings are looked for, in order: this plugin's own file, then KosHome's DataCompressor app's.
    /// DataCompressor was never a standalone plugin before; AetherPress's settings are imported separately, only when
    /// neither file exists. <paramref name="configRoot"/> is the pluginConfigs folder.</summary>
    public static string[] Candidates(string ownPath, string configRoot) =>
    [
        ownPath,
        Path.Combine(configRoot, "KosHome", OldId + ".json"),
    ];

    public static string Serialize(object config) =>
        JsonConvert.SerializeObject(config, Formatting.Indented, new JsonSerializerSettings
        {
            TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
            TypeNameHandling = TypeNameHandling.Objects,
        });

    public static T? Deserialize<T>(string json) where T : class =>
        JsonConvert.DeserializeObject<T>(json, new JsonSerializerSettings
        {
            TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
            TypeNameHandling = TypeNameHandling.Objects,
            SerializationBinder = new TypeBinder(),
        });

    /// <summary>Resolves "$type" without ever loading an assembly by name: only this plugin's own types (under their
    /// own or an <see cref="OldNames"/> name) and System / System.Collections.Generic types from CoreLib are allowed.</summary>
    private sealed class TypeBinder : ISerializationBinder
    {
        private static readonly Assembly Own = typeof(TypeBinder).Assembly;
        private static readonly Assembly Core = typeof(object).Assembly;
        private static readonly string OwnName = Own.GetName().Name!;

        public Type BindToType(string? assemblyName, string typeName)
        {
            var full = assemblyName is null ? typeName : $"{typeName}, {assemblyName}";
            Type? type = null;
            if (TypeName.TryParse(full, out var parsed))
                type = Resolve(parsed);
            return type ?? throw new JsonSerializationException($"Settings type not allowed: {full}");
        }

        public void BindToName(Type serializedType, out string? assemblyName, out string? typeName) =>
            throw new NotSupportedException("Reading only; Serialize uses the default binder.");

        private static Type? Resolve(TypeName n)
        {
            if (n.IsConstructedGenericType)
            {
                var def = Resolve(n.GetGenericTypeDefinition());
                var args = n.GetGenericArguments().Select(Resolve).ToArray();
                return def is null || args.Any(a => a is null) ? null : def.MakeGenericType(args!);
            }

            if (n.IsSZArray)
                return Resolve(n.GetElementType())?.MakeArrayType();
            if (!n.IsSimple)
                return null;

            var asm = n.AssemblyName?.Name;
            var name = n.FullName;
            if (asm == OwnName && name.StartsWith(Name + ".", StringComparison.Ordinal))
                return Own.GetType(name);
            foreach (var (oldAsm, prefix) in OldNames)
            {
                if (asm == oldAsm && name.StartsWith(prefix, StringComparison.Ordinal))
                    return Own.GetType(Name + "." + name[prefix.Length..]);
            }

            if (asm is null or "System.Private.CoreLib" or "mscorlib")
            {
                var t = Core.GetType(name);
                return t is not null && (t.Namespace == "System.Collections.Generic" ||
                                         (t.Namespace == "System" && (t.IsPrimitive || t.IsEnum || t == typeof(string) ||
                                          t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset) ||
                                          t == typeof(TimeSpan) || t == typeof(Guid) || t == typeof(Nullable<>))))
                           ? t
                           : null;
            }

            return null;
        }
    }
}
