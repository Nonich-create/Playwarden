#nullable enable

namespace UnityAiBridge.Sdk
{
    /// <summary>What a tool may change. The user turns each level on or off in Preferences.</summary>
    public enum AccessLevel
    {
        ReadOnly,
        SceneWrite,
        AssetWrite,
        ScriptWrite,
        ProjectSettingsWrite,
        PackageManagement,
        BuildExecution,
        CodeExecution,
        Administrative
    }
}
