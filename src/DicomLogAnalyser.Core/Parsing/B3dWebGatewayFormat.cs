using System.Globalization;
using System.Text.RegularExpressions;
using DicomLogAnalyser.Core.Model;

namespace DicomLogAnalyser.Core.Parsing;

/// <summary>
/// Logs of the B3D (3Dnet) services, all written in the same layout: Gateway, IIS (web and viewer services), VOL
/// (volumizer), MSI and Updater, e.g. <c>INF 2026.11.03 09:40:29 SPS - message</c>, <c>WARNING 2026.11.03 05:00:17 SML -
/// message</c>, <c>EXCEPTION 2026.12.13 15:12:43 MSIServiceApp (a) Error! - ErrorMessage:...</c>, or without a category,
/// <c>WARNING 2026.12.13 08:00:01 HttpDispatchServer read exception: ...</c>. Timestamps carry no time-zone
/// information: they are the server's local wall-clock time. The format id is kept for indexes made before the other
/// services were supported.
/// </summary>
public sealed partial class B3dWebGatewayFormat : ILogFormat
{
    public const string FormatId = "b3dweb-gateway";

    /// <summary>Category of lines written without one.</summary>
    public const string NoCategory = "(none)";

    public string Id => FormatId;

    public string DisplayName => "B3D services (Gateway, IIS, VOL, MSI)";

    /// <summary>
    /// Level, date and time, then either a category (a code such as <c>SPS</c>, or a short name such as
    /// <c>MSIServiceApp (a) Error!</c>: letters, digits, spaces and <c>_ ( ) ! . [ ]</c>, at most 60 characters, never a
    /// colon or comma) followed by <c> - </c>, or directly the message.
    /// </summary>
    [GeneratedRegex(@"^(?<lvl>[A-Z]{3,10})[ \t]+(?<y>\d{4})\.(?<mo>\d{2})\.(?<d>\d{2})[ \t]+(?<h>\d{2}):(?<mi>\d{2}):(?<s>\d{2})(?:[.,](?<f>\d{1,7}))?[ \t]+(?:(?<cat>[A-Za-z][A-Za-z0-9_ ()!.\[\]]{0,59}?)[ \t]+-(?:[ \t](?<msg>.*))?|(?<msg>\S.*))$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 250)]
    private static partial Regex Header();

    public RecordHeader? TryParseHeader(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Length < 24 || line.Length > 16 * 1024 || !char.IsAsciiLetterUpper(line[0])) return null;
        Match m;
        try
        {
            m = Header().Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (!m.Success) return null;
        var levelText = m.Groups["lvl"].Value;
        var level = MapLevel(levelText);
        if (level is null) return null;
        if (!FormatHelpers.TryBuildDate(m, out var timestamp)) return null;
        return new RecordHeader(level.Value, levelText, timestamp, null, m.Groups["cat"].Success ? m.Groups["cat"].Value.Trim() : NoCategory, null, m.Groups["msg"].Value);
    }

    internal static EventLevel? MapLevel(string text) => text switch
    {
        "TRC" or "TRACE" or "VRB" or "VERBOSE" => EventLevel.Trace,
        "DBG" or "DEBUG" => EventLevel.Debug,
        "INF" or "INFO" or "INFORMATION" => EventLevel.Info,
        "WRN" or "WARN" or "WARNING" => EventLevel.Warning,
        "ERR" or "ERROR" or "EXC" or "EXCEPTION" => EventLevel.Error,
        "FTL" or "FATAL" or "CRITICAL" or "CRT" => EventLevel.Fatal,
        _ => null,
    };
}

internal static class FormatHelpers
{
    public static bool TryBuildDate(Match m, out DateTime value)
    {
        value = default;
        static int I(Match m, string g) => int.Parse(m.Groups[g].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        int y = I(m, "y"), mo = I(m, "mo"), d = I(m, "d"), h = I(m, "h"), mi = I(m, "mi"), s = I(m, "s");
        if (y < 1990 || y > 2200 || mo is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo) || h > 23 || mi > 59 || s > 59) return false;
        var ticks = 0L;
        var f = m.Groups["f"];
        if (f.Success)
        {
            var digits = f.Value.PadRight(7, '0');
            ticks = long.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        value = new DateTime(y, mo, d, h, mi, s, DateTimeKind.Unspecified).AddTicks(ticks);
        return true;
    }
}
