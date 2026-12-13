namespace Clipt.Core;

/// <summary>
/// UI language. English is the default; Dutch is the only other option for now. Every user-facing text is written
/// as T("English", "Nederlands") at the place it is shown, so both versions stay side by side and nothing gets lost.
/// </summary>
public static class Lang
{
    /// <summary>Set from Settings.Language at start (and by the recorder when settings change).</summary>
    public static bool Dutch { get; set; }

    public static void Apply(string? language) => Dutch = language == "nl";

    public static string T(string en, string nl) => Dutch ? nl : en;
}
