#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.PackageManager;
using UnityEngine;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Tools
{
    public sealed class TypeEntry
    {
        public string FullName { get; set; } = "";

        public string Assembly { get; set; } = "";

        /// <summary>class, struct, enum, interface or delegate.</summary>
        public string Kind { get; set; } = "class";

        public string? BaseType { get; set; }

        public bool IsAbstract { get; set; }

        /// <summary>True: a class that can be added to an object as a component.</summary>
        public bool IsComponent { get; set; }

        /// <summary>The script file; null for a class of Unity or of a library, and for a file that is not named as its class.</summary>
        public string? Source { get; set; }
    }

    public sealed class FindTypesResult
    {
        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<TypeEntry> Types { get; set; } = new List<TypeEntry>();
    }

    public sealed class SerializedFieldInfo
    {
        /// <summary>The path for set_component_property and set_asset_properties.</summary>
        public string Name { get; set; } = "";

        public string Type { get; set; } = "";

        /// <summary>True: Unity does not show it in the Inspector.</summary>
        public bool? Hidden { get; set; }
    }

    public sealed class TypeInfoResult
    {
        public TypeEntry Type { get; set; } = new TypeEntry();

        public List<string>? Interfaces { get; set; }

        /// <summary>What the Inspector shows and what the property tools write, including the fields of base classes of the project.</summary>
        public List<SerializedFieldInfo> SerializedFields { get; set; } = new List<SerializedFieldInfo>();

        public List<string> Fields { get; set; } = new List<string>();

        public List<string> Properties { get; set; } = new List<string>();

        public List<string> Methods { get; set; } = new List<string>();

        public List<string> Events { get; set; } = new List<string>();

        /// <summary>What was left out because a list is too long.</summary>
        public string? Truncated { get; set; }

        /// <summary>Where the serialized properties are when the class has them and they are not listed.</summary>
        public string? Note { get; set; }
    }

    /// <summary>The classes of the compiled project, as the editor knows them: no file is read.</summary>
    public static class TypeTools
    {
        private const string Category = "Types";
        private const int MaxMembers = 200;
        private const int MaxCandidates = 10;
        private const char GenericMark = (char)96;

        private const string NativeNote =
            "Unity keeps the serialized properties of this class in native code, so they are not listed. "
            + "get_component_properties shows them for a component of an object, get_asset for an asset.";

        private static List<Type>? _all;
        private static int _assemblies;
        private static HashSet<string>? _project;

        [BridgeTool(
            "find_types",
            "Finds classes, structs, enums and interfaces by a part of the name, and those that derive from a class or implement an interface. "
            + "By default only the code of the project: Assets and the packages of the project. A script must be compiled to be found; call recompile after a change. "
            + "Gives the script file of each class when its file is named as the class.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static FindTypesResult FindTypes(
            [ToolParam("A part of the name, in any case, such as Health. Default: all.")] string? query = null,
            [ToolParam("A class or an interface; only types derived from it, such as MonoBehaviour, ScriptableObject or IDamageable.")] string? baseType = null,
            [ToolParam("True: look at the classes of Unity and of installed packages too.")] bool includeEngine = false,
            [ToolParam("The most types to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var project = ProjectAssemblies();
            IEnumerable<Type> source = baseType != null
                ? TypeCache.GetTypesDerivedFrom(Resolve(baseType))
                : AllTypes();
            var found = source
                .Where(t => (includeEngine || project.Contains(t.Assembly.GetName().Name ?? "")) && !IsGenerated(t))
                .Where(t => string.IsNullOrWhiteSpace(query)
                            || (t.FullName ?? t.Name).IndexOf(query!.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(t => t.FullName, StringComparer.Ordinal)
                .ToList();
            return new FindTypesResult
            {
                Total = found.Count,
                Types = Paging.Slice(found, page, out var next).Select(Describe).ToList(),
                NextCursor = next
            };
        }

        [BridgeTool(
            "get_type_info",
            "Describes one class, struct, enum or interface: its base class, the public members, the fields that Unity serializes, which are the properties "
            + "that set_component_property and set_asset_properties write, and the script file. Works for classes of Unity too, such as Rigidbody, but their serialized "
            + "properties are in native code and are not listed: get_component_properties shows them for a component, get_asset for an asset.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static TypeInfoResult GetTypeInfo(
            [ToolParam("Short or full class name, such as Health or MyGame.Health; 'Name, Assembly' tells apart classes with the same name.")] string type,
            [ToolParam("True: also the members of base classes, which includes those of MonoBehaviour.")] bool includeInherited = false)
        {
            var t = Resolve(type);
            var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | (includeInherited ? BindingFlags.FlattenHierarchy : BindingFlags.DeclaredOnly);
            var cut = new List<string>();
            var info = new TypeInfoResult
            {
                Type = Describe(t),
                Interfaces = t.GetInterfaces().Where(i => t.BaseType == null || !i.IsAssignableFrom(t.BaseType)).Select(Name).OrderBy(n => n, StringComparer.Ordinal).ToList(),
                SerializedFields = SerializedFields(t),
                Fields = Limit(t.GetFields(flags).Where(f => !f.IsSpecialName).Select(Describe), "fields", cut),
                Properties = Limit(t.GetProperties(flags).Select(Describe), "properties", cut),
                Methods = Limit(t.GetMethods(flags).Where(m => !m.IsSpecialName).Select(Describe), "methods", cut),
                Events = Limit(t.GetEvents(flags).Select(e => $"{(IsStatic(e) ? "static " : "")}{Name(e.EventHandlerType)} {e.Name}"), "events", cut)
            };
            if (info.Interfaces.Count == 0)
            {
                info.Interfaces = null;
            }

            info.Truncated = cut.Count > 0 ? string.Join(", ", cut) : null;
            info.Note = IsNative(t) ? NativeNote : null;
            return info;
        }

        // ----- types -----

        /// <exception cref="ToolException">There is no such type, or several.</exception>
        private static Type Resolve(string name)
        {
            var comma = (name ?? "").IndexOf(',');
            var wanted = Normalize(comma < 0 ? name ?? "" : name!.Substring(0, comma));
            var assembly = comma < 0 ? null : name!.Substring(comma + 1).Trim();
            if (wanted.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The name of the type is empty.");
            }

            var all = AllTypes().Where(t => assembly == null || string.Equals(t.Assembly.GetName().Name, assembly, StringComparison.OrdinalIgnoreCase)).ToList();
            var matches = Match(all, t => Normalize(t.FullName ?? t.Name), wanted);
            if (matches.Count == 0)
            {
                matches = Match(all, t => t.Name, wanted);
            }

            if (matches.Count == 1)
            {
                return matches[0];
            }

            if (matches.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"There is no type '{name}'.",
                    "Find the name with find_types. A script must be compiled before its classes are found: call recompile.");
            }

            var sameName = matches.Select(t => t.FullName).Distinct().Count() < matches.Count;
            var shown = matches.Take(MaxCandidates).Select(t => sameName ? $"{t.FullName}, {t.Assembly.GetName().Name}" : t.FullName);
            throw new ToolException(
                ToolErrorCodes.AmbiguousObject,
                $"{matches.Count} types match '{name}': {string.Join(sameName ? "; " : ", ", shown)}{(matches.Count > MaxCandidates ? ", ..." : "")}.",
                sameName ? "Use the full name with the assembly, as listed." : "Use the full name with the namespace.");
        }

        private static List<Type> Match(List<Type> types, Func<Type, string> nameOf, string wanted)
        {
            var sameCase = types.Where(t => nameOf(t) == wanted).ToList();
            return sameCase.Count > 0 ? sameCase : types.Where(t => string.Equals(nameOf(t), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private static string Normalize(string name)
        {
            return name.Trim().Replace('+', '.').Replace('/', '.');
        }

        private static List<Type> AllTypes()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (_all == null || _assemblies != assemblies.Length)
            {
                var types = new List<Type>();
                foreach (var assembly in assemblies)
                {
                    try
                    {
                        types.AddRange(assembly.GetTypes());
                    }
                    catch (ReflectionTypeLoadException e)
                    {
                        // The types that do load are enough.
                        types.AddRange(e.Types.Where(t => t != null)!);
                    }
                    catch (Exception e) when (e is NotSupportedException || e is FileNotFoundException)
                    {
                        // A dynamic assembly has nothing to list.
                    }
                }

                _all = types;
                _assemblies = assemblies.Length;
                _project = null;
            }

            return _all;
        }

        // Assemblies made of files in Assets or in a package of the project: embedded, or a folder that the manifest points to.
        private static HashSet<string> ProjectAssemblies()
        {
            AllTypes();
            if (_project != null)
            {
                return _project;
            }

            var own = new Dictionary<string, bool>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assembly in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                if (assembly.sourceFiles.Any(f => IsOwn(f, own)))
                {
                    names.Add(assembly.name);
                }
            }

            return _project = names;
        }

        private static bool IsOwn(string file, Dictionary<string, bool> cache)
        {
            if (file.StartsWith("Assets/", StringComparison.Ordinal))
            {
                return true;
            }

            if (!file.StartsWith("Packages/", StringComparison.Ordinal))
            {
                return false;
            }

            var key = file.Split('/').ElementAtOrDefault(1) ?? "";
            if (!cache.TryGetValue(key, out var own))
            {
                var source = PackageInfo.FindForAssetPath(file)?.source;
                cache[key] = own = source == PackageSource.Embedded || source == PackageSource.Local;
            }

            return own;
        }

        private static bool IsGenerated(Type type)
        {
            return type.IsDefined(typeof(CompilerGeneratedAttribute), false) || type.Name.IndexOf('<') >= 0;
        }

        private static TypeEntry Describe(Type type)
        {
            return new TypeEntry
            {
                FullName = type.FullName ?? type.Name,
                Assembly = type.Assembly.GetName().Name ?? "",
                Kind = type.IsEnum ? "enum" : type.IsInterface ? "interface" : typeof(Delegate).IsAssignableFrom(type) ? "delegate" : type.IsValueType ? "struct" : "class",
                BaseType = type.BaseType != null && !type.IsEnum && !type.IsValueType ? type.BaseType.FullName : null,
                IsAbstract = type.IsAbstract && !type.IsSealed && !type.IsInterface,
                IsComponent = typeof(MonoBehaviour).IsAssignableFrom(type) && !type.IsAbstract && !type.ContainsGenericParameters,
                Source = SourceOf(type)
            };
        }

        // Only a file named as the class is known: Unity does not say where else a class is.
        private static string? SourceOf(Type type)
        {
            var outer = type;
            while (outer.DeclaringType != null)
            {
                outer = outer.DeclaringType;
            }

            var name = outer.Name;
            var tick = name.IndexOf(GenericMark);
            if (tick >= 0)
            {
                name = name.Substring(0, tick);
            }

            return AssetDatabase.FindAssets(name + " t:MonoScript")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith("/" + name + ".cs", StringComparison.Ordinal))
                .FirstOrDefault(p => AssetDatabase.LoadAssetAtPath<MonoScript>(p)?.GetClass() == outer);
        }

        // A component or an asset that is not made of a script.
        private static bool IsNative(Type type)
        {
            return typeof(Object).IsAssignableFrom(type) && !typeof(MonoBehaviour).IsAssignableFrom(type) && !typeof(ScriptableObject).IsAssignableFrom(type);
        }

        // ----- members -----

        private static List<SerializedFieldInfo> SerializedFields(Type type)
        {
            var fields = new List<SerializedFieldInfo>();
            if (type.IsInterface || type.IsEnum || typeof(Delegate).IsAssignableFrom(type))
            {
                return fields;
            }

            // The base classes first, as in the Inspector; those of Unity itself have no fields of the project.
            var chain = new List<Type>();
            for (var t = type; t != null && t != typeof(object) && t != typeof(MonoBehaviour) && t != typeof(ScriptableObject)
                               && t != typeof(Component) && t != typeof(Object) && t != typeof(Behaviour); t = t.BaseType)
            {
                chain.Insert(0, t);
            }

            foreach (var t in chain)
            {
                foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (IsSerialized(field))
                    {
                        fields.Add(new SerializedFieldInfo
                        {
                            Name = field.Name,
                            Type = Name(field.FieldType),
                            Hidden = field.IsDefined(typeof(HideInInspector), true) ? true : (bool?)null
                        });
                    }
                }
            }

            return fields;
        }

        private static bool IsSerialized(FieldInfo field)
        {
            if (field.IsStatic || field.IsInitOnly || field.IsLiteral || field.IsNotSerialized || field.IsDefined(typeof(CompilerGeneratedAttribute), false))
            {
                return false;
            }

            if (field.IsDefined(typeof(SerializeReference), false))
            {
                return true;
            }

            return (field.IsPublic || field.IsDefined(typeof(SerializeField), false)) && IsSerializable(field.FieldType);
        }

        // What Unity does with the type of a field, as far as it can be told without asking Unity.
        private static bool IsSerializable(Type type)
        {
            if (type.IsArray)
            {
                return type.GetArrayRank() == 1 && IsSerializable(type.GetElementType()!);
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                return IsSerializable(type.GetGenericArguments()[0]);
            }

            if (type.IsPrimitive || type == typeof(string) || type.IsEnum || typeof(Object).IsAssignableFrom(type))
            {
                return true;
            }

            if (type == typeof(AnimationCurve) || type == typeof(Gradient) || (type.Namespace == "UnityEngine" && type.IsValueType))
            {
                return true;
            }

            // Dictionary and the like are marked as serializable, but Unity does not serialize them.
            return !type.IsAbstract && !type.IsInterface && !typeof(Delegate).IsAssignableFrom(type) && type.IsDefined(typeof(SerializableAttribute), false)
                   && !(type.Namespace ?? "").StartsWith("System", StringComparison.Ordinal);
        }

        private static List<string> Limit(IEnumerable<string> members, string what, List<string> cut)
        {
            var all = members.OrderBy(m => m, StringComparer.Ordinal).ToList();
            if (all.Count > MaxMembers)
            {
                cut.Add($"{all.Count - MaxMembers} of {all.Count} {what}");
            }

            return all.Take(MaxMembers).ToList();
        }

        private static string Describe(FieldInfo field)
        {
            var mark = field.IsLiteral ? "const " : field.IsStatic ? "static " : "";
            return $"{mark}{Name(field.FieldType)} {field.Name}{(field.IsInitOnly ? " (readonly)" : "")}";
        }

        private static string Describe(PropertyInfo property)
        {
            var get = property.GetMethod is { IsPublic: true } ? "get; " : "";
            var set = property.SetMethod is { IsPublic: true } ? "set; " : "";
            var index = property.GetIndexParameters();
            var name = index.Length == 0 ? property.Name : $"this[{string.Join(", ", index.Select(p => Name(p.ParameterType) + " " + p.Name))}]";
            return $"{(property.GetMethod?.IsStatic == true || property.SetMethod?.IsStatic == true ? "static " : "")}{Name(property.PropertyType)} {name} {{ {get}{set}}}";
        }

        private static string Describe(MethodInfo method)
        {
            var generic = method.IsGenericMethodDefinition ? $"<{string.Join(", ", method.GetGenericArguments().Select(a => a.Name))}>" : "";
            var parameters = string.Join(", ", method.GetParameters().Select(p => Name(p.ParameterType) + " " + p.Name));
            return $"{(method.IsStatic ? "static " : "")}{Name(method.ReturnType)} {method.Name}{generic}({parameters})";
        }

        private static bool IsStatic(EventInfo e)
        {
            return e.AddMethod?.IsStatic == true;
        }

        private static string Name(Type type)
        {
            if (type.IsArray)
            {
                return Name(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            }

            if (type.IsByRef)
            {
                return Name(type.GetElementType()!) + "&";
            }

            if (type == typeof(void))
            {
                return "void";
            }

            if (type.IsGenericType)
            {
                var name = type.Name.Substring(0, type.Name.IndexOf(GenericMark));
                var args = type.GetGenericArguments().Select(Name).ToList();
                return name == "Nullable" ? args[0] + "?" : $"{name}<{string.Join(", ", args)}>";
            }

            return type.IsGenericParameter ? type.Name : type.DeclaringType != null ? Name(type.DeclaringType) + "." + type.Name : type.Name;
        }
    }
}
