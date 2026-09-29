namespace PlatformTools.App.Services;

// Shared messages must not depend on a desktop UI framework.
public static class RuntimeText
{
    public static bool IsEnglish { get; set; }
    public static string T(string chinese, string english) => IsEnglish ? english : chinese;
}
