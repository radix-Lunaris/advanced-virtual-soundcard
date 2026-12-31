using System.Globalization;

namespace Auralis.DeviceSetup;

internal static class DriverUpdateVersion
{
    internal static void AssertForward(string previousInf, string nextInf)
    {
        var previous = Read(previousInf);
        var next = Read(nextInf);
        // Windows ranks the date before the version. Explicit same-version
        // repair is permitted; only the dedicated rollback path may downgrade.
        if (next.Date < previous.Date || (next.Date == previous.Date && next.Version < previous.Version))
            throw new InvalidOperationException("The update package has an older DriverVer than the previous package. Refusing an implicit driver downgrade.");
    }

    private static (DateOnly Date, Version Version) Read(string text)
    {
        string? section = null;
        var values = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Split(';', 2)[0].Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            if (!string.Equals(section, "Version", StringComparison.OrdinalIgnoreCase)) continue;
            int equals = line.IndexOf('=');
            if (equals > 0 && line[..equals].Trim().Equals("DriverVer", StringComparison.OrdinalIgnoreCase))
                values.Add(line[(equals + 1)..].Trim());
        }
        if (values.Count == 1)
        {
            string[] parts = values[0].Split(',');
            if (parts.Length == 2 && DateOnly.TryParseExact(parts[0].Trim(), ["MM/dd/yyyy", "M/d/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                Version.TryParse(parts[1].Trim(), out var version) && version.Build >= 0 && version.Revision >= 0 &&
                new[] { version.Major, version.Minor, version.Build, version.Revision }.All(part => part <= 65535))
                return (date, version);
        }
        throw new InvalidDataException("Both update packages must declare exactly one valid four-component DriverVer in their Version section.");
    }
}
