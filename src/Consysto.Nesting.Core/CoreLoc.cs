namespace Consysto.Nesting.Core;

public static class CoreLoc
{
    public static bool IsEnglish { get; set; }
    public static string T(string ru, string en) => IsEnglish ? en : ru;
}
