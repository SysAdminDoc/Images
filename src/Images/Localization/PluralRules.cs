using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Images.Localization;

/// <summary>
/// V140-326: the CLDR plural category of a count in a culture ("One", "Few", "Many" and so on), so a
/// Polish or Russian translation can say "2 pliki" and "5 plików". .NET has no plural rules, so this
/// asks the ICU that ships with Windows: icu.dll since Windows 10 version 1903, else icuin.dll (1703),
/// which wants COM set up on the calling thread. Without either, or for a culture ICU doesn't know,
/// every culture gets the English rule: "One" for exactly 1, "Other" for the rest.
/// </summary>
internal static class PluralRules
{
    // U_USING_DEFAULT_WARNING: ICU fell back to its root rules, which only know "other".
    private const int UsingDefaultWarning = -127;
    private const uint CoInitMultithreaded = 0;

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<string, nint> RulesByCulture = new(StringComparer.OrdinalIgnoreCase);
    private static Icu? _icu;
    private static bool _loaded;
    private static string[] _libraries = ["icu.dll", "icuin.dll"];

    /// <summary>The ICU libraries tried in turn. Tests point it at missing names to take one away.</summary>
    internal static string[] Libraries
    {
        get => _libraries;
        set
        {
            lock (Gate)
            {
                _libraries = value;
                _loaded = false;
                _icu = null;
                RulesByCulture.Clear();
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OpenRules([MarshalAs(UnmanagedType.LPStr)] string locale, ref int status);

    // ICU writes UTF-16 (UChar); without CharSet.Unicode the char[] is marshaled as ANSI bytes.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int SelectKeyword(nint rules, double number, [Out] char[] keyword, int capacity, ref int status);

    private sealed record Icu(OpenRules Open, SelectKeyword Select, bool NeedsCom);

    public static string Category(CultureInfo culture, long count)
    {
        var english = count == 1 ? "One" : "Other";
        // The pseudo-locales (qps-ploc and friends) carry the English words, and ICU answers for them
        // with its root rule, which calls every count "other".
        if (culture.Name.Length == 0 || culture.Name.StartsWith("qps-", StringComparison.OrdinalIgnoreCase) || Load() is not { } icu)
            return english;

        var rules = RulesByCulture.GetOrAdd(culture.Name, name => WithCom(icu, () =>
        {
            var status = 0;
            var opened = icu.Open(name.Replace('-', '_'), ref status);
            return status > 0 || status == UsingDefaultWarning ? 0 : opened;
        }));
        if (rules == 0)
            return english;

        var keyword = new char[32];
        var length = WithCom(icu, () =>
        {
            var status = 0;
            var written = icu.Select(rules, count, keyword, keyword.Length, ref status);
            return status > 0 ? 0 : written;
        });
        return length switch
        {
            <= 0 or > 32 => english,
            _ => new string(keyword, 0, length) switch
            {
                "zero" => "Zero",
                "one" => "One",
                "two" => "Two",
                "few" => "Few",
                "many" => "Many",
                _ => "Other",
            },
        };
    }

    private static Icu? Load()
    {
        lock (Gate)
        {
            if (_loaded)
                return _icu;
            _loaded = true;
            foreach (var library in _libraries)
            {
                if (NativeLibrary.TryLoad(library, typeof(PluralRules).Assembly, DllImportSearchPath.System32, out var handle) &&
                    NativeLibrary.TryGetExport(handle, "uplrules_open", out var open) &&
                    NativeLibrary.TryGetExport(handle, "uplrules_select", out var select))
                {
                    _icu = new Icu(
                        Marshal.GetDelegateForFunctionPointer<OpenRules>(open),
                        Marshal.GetDelegateForFunctionPointer<SelectKeyword>(select),
                        NeedsCom: !library.Equals("icu.dll", StringComparison.OrdinalIgnoreCase));
                    break;
                }
            }

            return _icu;
        }
    }

    // The split libraries of Windows 10 1703 to 1809 want COM on the thread that calls them.
    private static T WithCom<T>(Icu icu, Func<T> call)
    {
        if (!icu.NeedsCom)
            return call();

        var initialized = CoInitializeEx(0, CoInitMultithreaded);
        try
        {
            return call();
        }
        finally
        {
            if (initialized >= 0)
                CoUninitialize();
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
