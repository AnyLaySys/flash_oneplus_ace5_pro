using System.Globalization;
using System.Text.RegularExpressions;

namespace Flash.Core;

public static class CommandProgress
{
    public static bool TryParse(string line, out double percent)
    {
        var match = Regex.Match(line, @"^\s*\[[=\s]*(\d+(?:\.\d+)?)%[=\s]*\]\s*$");
        percent = 0;
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out percent) && percent <= 100;
    }
}
