using System.Reflection;
using RampStart.Core.Actions;
using RampStart.Core.Conditions;

namespace RampStart.Core.Config;

/// <summary>Marks an ActionBase or Condition subclass with the "type" name used in config.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class RampTypeAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>
/// Maps config "type" names to classes. Built-in types are discovered from this assembly;
/// plugins are any DLLs in the plugins folder containing [RampType] classes.
/// </summary>
public static class TypeRegistry
{
    private static readonly Dictionary<string, Type> ActionTypes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Type> ConditionTypes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> LoadedPluginPaths = new(StringComparer.OrdinalIgnoreCase);
    private static bool _builtInsLoaded;

    public static IReadOnlyDictionary<string, Type> Actions { get { EnsureBuiltIns(); return ActionTypes; } }
    public static IReadOnlyDictionary<string, Type> Conditions { get { EnsureBuiltIns(); return ConditionTypes; } }

    private static void EnsureBuiltIns()
    {
        if (_builtInsLoaded) return;
        _builtInsLoaded = true;
        Scan(typeof(TypeRegistry).Assembly);
    }

    public static void Scan(Assembly asm)
    {
        foreach (var t in asm.GetTypes())
        {
            if (t.IsAbstract) continue;
            foreach (var attr in t.GetCustomAttributes<RampTypeAttribute>())
            {
                if (typeof(ActionBase).IsAssignableFrom(t)) ActionTypes[attr.Name] = t;
                else if (typeof(Condition).IsAssignableFrom(t)) ConditionTypes[attr.Name] = t;
            }
        }
    }

    public static void LoadPlugins(string folder)
    {
        EnsureBuiltIns();
        if (!Directory.Exists(folder)) return;
        foreach (var dll in Directory.EnumerateFiles(folder, "*.dll"))
        {
            if (!LoadedPluginPaths.Add(dll)) continue;
            try
            {
                Scan(Assembly.LoadFrom(dll));
                Log.Info($"Loaded plugin {Path.GetFileName(dll)}");
            }
            catch (Exception ex)
            {
                Log.Error($"Plugin {Path.GetFileName(dll)} failed to load", ex);
            }
        }
    }
}
