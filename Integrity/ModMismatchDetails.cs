using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ServerManager;

// Display only. The index refers to the exact sorted manifest the client sent.
// Neither presentation includes hashes, GUIDs, paths or raw diagnostic text.
internal sealed class ModMismatchDetails
{
    private const int MaxRows = 128;
    private readonly List<string> _install = new(), _remove = new(), _update = new();
    private enum Group { Missing, Disallowed, Version, Build, Unknown }
    private readonly SortedDictionary<Group, List<string>> _operatorRows = new();

    private static bool ValidVersion(string value) =>
        IntegrityManifestEntry.DiagnosticVersion(value).Length != 0;

    internal void Add(char action, int index, string label, IReadOnlyList<string>? versions, string? reported)
    {
        // Never present a partial list as the complete set of approved versions.
        if (versions == null || !CompleteVersions(versions)) versions = Array.Empty<string>();
        string expected = string.Join(",", versions);
        string row = "\n" + action + "|" + index.ToString(CultureInfo.InvariantCulture) + "|" + label + "|" + expected;
        (action == 'I' ? _install : action == 'R' ? _remove : _update).Add(row);
        string actual = IntegrityManifestEntry.DiagnosticVersion(reported);
        Group group = Classify(action, versions, actual);
        // Compare the complete list, but keep a single mod from filling the webhook.
        string accepted = string.Join(", ", versions.Take(3)) + (versions.Count > 3 ? ", …" : "");
        string line = group switch
        {
            Group.Missing => WithVersion(label, accepted),
            Group.Version => label + " — Accepted: " + accepted + " / Reported: " + actual,
            Group.Unknown when accepted.Length != 0 => label + " — Accepted: " + accepted,
            Group.Unknown when actual.Length != 0 => label + " — Reported: " + actual,
            _ => WithVersion(label, actual)
        };
        AddRow(_operatorRows, group, line);
    }

    private static bool CompleteVersions(IReadOnlyList<string> versions) =>
        versions.Count is > 0 and <= 32 && versions.All(ValidVersion);

    private static Group Compare(IReadOnlyList<string> versions, string actual) =>
        actual.Length == 0 || !CompleteVersions(versions) ? Group.Unknown :
        versions.Contains(actual, StringComparer.Ordinal) ? Group.Build : Group.Version;

    internal static string AuditComparison(IReadOnlyList<string> versions, string actual) =>
        Compare(versions, actual) switch
        {
            Group.Build => "same_version_different_dll",
            Group.Version => "version_mismatch",
            _ => "unknown"
        };

    // An unknown version cannot distinguish an older release from a different build.
    private static Group Classify(char action, IReadOnlyList<string> versions, string actual) =>
        action == 'I' ? Group.Missing : action == 'R' ? Group.Disallowed : Compare(versions, actual);

    private static string WithVersion(string name, string version) =>
        version.Length == 0 ? name : name + " (" + version + ")";

    private static void AddRow(SortedDictionary<Group, List<string>> groups, Group group, string line)
    {
        if (!groups.TryGetValue(group, out var rows)) groups.Add(group, rows = new List<string>());
        rows.Add(line);
    }

    // Share each output budget across categories so a long missing list
    // cannot hide every removal or version mismatch.
    private static IEnumerable<(int Section, string Row)> Interleave(List<string>[] groups)
    {
        int longest = groups.Max(group => group.Count);
        for (int i = 0; i < longest; ++i)
            for (int section = 0; section < groups.Length; ++section)
                if (i < groups[section].Count) yield return (section, groups[section][i]);
    }

    internal string OperatorSummary()
    {
        if (_operatorRows.Count == 0) return "";
        string[] headings = { "Missing required mods", "Disallowed mods", "Version mismatch",
            "Same reported version, different DLL", "Unapproved DLL" };
        var text = new StringBuilder("Mod requirements not met");
        var sections = new List<StringBuilder>();
        int remaining = 1024 - text.Length - 48;
        foreach (var group in _operatorRows)
        {
            string heading = "\n\n" + headings[(int)group.Key] + " (" + group.Value.Count + ")";
            sections.Add(new StringBuilder(heading));
            remaining -= heading.Length;
        }
        int omitted = 0;
        foreach (var (section, row) in Interleave(_operatorRows.Values.ToArray()))
        {
            string line = "\n• " + row;
            if (line.Length > remaining) { ++omitted; continue; }
            sections[section].Append(line);
            remaining -= line.Length;
        }
        foreach (var section in sections) text.Append(section);
        if (omitted > 0) text.Append("\n\n").Append(omitted).Append(" more not shown.");
        return text.ToString();
    }

    internal string? Encode()
    {
        var groups = new[] { _install, _remove, _update };
        var rows = new StringBuilder();
        int remaining = ProtocolPacketCodec.MaxModDetailsBytes - 10, shown = 0;
        foreach (var (_, row) in Interleave(groups))
        {
            if (shown >= MaxRows) break;
            int bytes = Encoding.UTF8.GetByteCount(row);
            if (bytes > remaining) continue;
            rows.Append(row);
            remaining -= bytes;
            ++shown;
        }
        int omitted = groups.Sum(group => group.Count) - shown;
        return shown == 0 ? null : omitted.ToString(CultureInfo.InvariantCulture) + rows;
    }

    internal static string Format(string payload, Func<int, string> installed, Func<string, string[], string> localize)
    {
        string T(string key, params string[] args) => localize(key, args);
        string Invalid() => T("sm_mod_report_invalid");
        string[] lines = payload.Split('\n');
        if (lines.Length < 2 || lines.Length > MaxRows + 1 ||
            !int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out int omitted))
            return Invalid();

        var groups = new SortedDictionary<Group, List<string>>();

        foreach (string line in lines.Skip(1))
        {
            string[] fields = line.Split('|');
            if (fields.Length != 4 ||
                !int.TryParse(fields[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int index) ||
                index < -1 || index >= 4096) return Invalid();
            string name = fields[2];
            if (name.Length == 0 || name.Length > 64 || name.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format || c is '<' or '>' or '\u2028' or '\u2029'))
                return Invalid();
            string[] versions = fields[3].Length == 0 ? Array.Empty<string>() : fields[3].Split(',');
            if (versions.Length > 32 || !versions.All(ValidVersion)) return Invalid();
            if (fields[0] is not ("I" or "R" or "U")) return Invalid();
            string actual = index < 0 ? "" : IntegrityManifestEntry.DiagnosticVersion(installed(index));
            Group group = Classify(fields[0][0], versions, actual);
            string expected = string.Join(", ", versions);
            AddRow(groups, group, group switch
            {
                Group.Version => T("sm_mod_versions", name, expected, actual),
                Group.Missing or Group.Unknown => WithVersion(name, expected),
                _ => WithVersion(name, actual)
            });
        }

        string[] headings = { "sm_mod_install_title", "sm_mod_remove_title", "sm_mod_version_title",
            "sm_mod_build_title", "sm_mod_update_title" };
        var text = new StringBuilder(T("sm_mod_mismatch"));
        foreach (var group in groups)
        {
            text.Append("\n\n").Append(T(headings[(int)group.Key]));
            foreach (string row in group.Value) text.Append("\n  ").Append(row);
        }
        if (omitted > 0) text.Append("\n\n").Append(T("sm_mod_omitted", omitted.ToString(CultureInfo.InvariantCulture)));
        return text.Append("\n\n").Append(T("sm_mod_restart")).ToString();
    }
}
