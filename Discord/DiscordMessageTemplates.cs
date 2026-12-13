using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ServerManager.Discord;

/// <summary>
/// Optional operator-written webhook layouts, one "&lt;event&gt;.json" file per event.
/// Nothing is ever created or rewritten: a missing file means the built-in message.
/// Templates only arrange values the dispatcher has already made safe to post.
/// </summary>
internal sealed class DiscordMessageTemplates
{
    private const int MaximumFileBytes = 32 * 1024;
    private const int MaximumEmbedCharacters = 6000;

    // File names are webhook filter names, or the narrower event kinds behind a group.
    private static readonly string[] Names = DiscordSettings.PublicEvents.Concat(new[]
    {
        "server.ready", "server.shutdown", "player.login", "player.leave", "raid.started", "raid.ended",
        "combat.pvp_kill", "security.detection", "security.response",
        "character.save_rejected", "character.validation_observed"
    }).ToArray();

    private static readonly HashSet<string> Placeholders = new(StringComparer.Ordinal)
    {
        "title", "description", "event", "player", "target", "text", "raid", "coordinates",
        "steam_id", "timestamp", "unix"
    };
    private static readonly Regex Placeholder = new(@"\{([a-z_]+)\}", RegexOptions.CultureInvariant);

    private readonly string[] _directories;
    private readonly Action<string> _log;
    // Replaced as a whole by Refresh (one caller at a time); read by Find on any thread.
    private volatile Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <param name="log">Receives file names and reasons, never file contents.</param>
    /// <param name="directories">Searched in order; the first one holding a file wins.</param>
    internal DiscordMessageTemplates(Action<string> log, params string[] directories)
    {
        _log = log;
        _directories = directories.Where(directory => !string.IsNullOrWhiteSpace(directory)).ToArray();
    }

    internal JObject? Find(IEnumerable<string> names)
    {
        Dictionary<string, Entry> entries = _entries;
        foreach (string name in names)
            if (entries.TryGetValue(name, out Entry? entry) && entry.Template != null) return entry.Template;
        return null;
    }

    /// <summary>Picks up added, edited and removed files. An invalid edit keeps the last valid layout.</summary>
    internal void Refresh()
    {
        Dictionary<string, Entry> previous = _entries;
        Dictionary<string, Entry> next = new(StringComparer.Ordinal);
        foreach (string name in Names)
        {
            string file = name + ".json";
            string? path = _directories.Select(directory => Path.Combine(directory, file)).FirstOrDefault(File.Exists);
            if (path == null) continue;
            previous.TryGetValue(name, out Entry? old);
            string text = string.Empty;
            string? unreadable = null;
            try { text = Read(path); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // Possibly still being saved. Try again on the next pass.
                if (old != null) next[name] = old;
                continue;
            }
            catch (InvalidDataException exception) { unreadable = text = exception.Message; }
            if (old != null && old.Path == path && old.Text == text)
            {
                next[name] = old;
                continue;
            }
            try
            {
                if (unreadable != null) throw new InvalidDataException(unreadable);
                next[name] = new Entry(path, text, Parse(text));
                _log("Discord message template loaded: " + file);
            }
            catch (Exception exception) when (exception is InvalidDataException || exception is JsonException)
            {
                JObject? retained = old?.Template;
                next[name] = new Entry(path, text, retained);
                string reason = exception is JsonReaderException json
                    ? "invalid JSON at line " + json.LineNumber.ToString(CultureInfo.InvariantCulture)
                    : exception is InvalidDataException ? exception.Message : "invalid JSON";
                _log("Discord message template " + file + " rejected (" + reason + "); using the " +
                    (retained == null ? "built-in message." : "last valid template."));
            }
        }
        foreach (string name in previous.Keys)
            if (!next.ContainsKey(name)) _log("Discord message template removed: " + name + ".json");
        _entries = next;
    }

    /// <summary>
    /// Fills a validated template. Returns null when nothing visible is left or the
    /// result exceeds Discord's limits, so the caller sends the built-in message.
    /// </summary>
    /// <param name="markdown">Escaped values, for message and embed text.</param>
    /// <param name="plain">Unescaped values, for the webhook display name.</param>
    internal static JObject? Render(JObject template, IReadOnlyDictionary<string, string> markdown,
        IReadOnlyDictionary<string, string> plain, int color)
    {
        JObject result = new();
        string content = Fill(template["content"], markdown, 2000);
        if (content.Length > 0) result["content"] = content;

        JArray embeds = new();
        int total = 0;
        foreach (JObject source in (template["embeds"] as JArray ?? new JArray()).OfType<JObject>())
        {
            JObject embed = new();
            Set(embed, "title", Fill(source["title"], markdown, 256));
            Set(embed, "description", Fill(source["description"], markdown, 4096));
            if (source["author"] is JObject author)
            {
                string name = Fill(author["name"], markdown, 256);
                if (name.Length > 0)
                {
                    JObject value = new() { ["name"] = name };
                    Copy(author, value, "url");
                    Copy(author, value, "icon_url");
                    embed["author"] = value;
                }
            }
            if (source["footer"] is JObject footer)
            {
                string text = Fill(footer["text"], markdown, 2048);
                if (text.Length > 0)
                {
                    JObject value = new() { ["text"] = text };
                    Copy(footer, value, "icon_url");
                    embed["footer"] = value;
                }
            }
            Copy(source, embed, "thumbnail");
            Copy(source, embed, "image");
            JArray fields = new();
            foreach (JObject field in (source["fields"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string name = Fill(field["name"], markdown, 256);
                string text = Fill(field["value"], markdown, 1024);
                if (name.Length == 0 || text.Length == 0) continue;
                fields.Add(new JObject
                {
                    ["name"] = name, ["value"] = text, ["inline"] = (bool?)field["inline"] ?? false
                });
                total += name.Length + text.Length;
            }
            if (fields.Count > 0) embed["fields"] = fields;
            if (embed.Count == 0) continue;
            total += Length(embed["title"]) + Length(embed["description"]) +
                Length(embed["author"]?["name"]) + Length(embed["footer"]?["text"]);
            Copy(source, embed, "url");
            embed["color"] = source["color"]?.DeepClone() ?? new JValue(color);
            if (source["timestamp"] != null) embed["timestamp"] = Value(markdown, "timestamp");
            embeds.Add(embed);
        }
        if (total > MaximumEmbedCharacters) return null;
        if (embeds.Count > 0) result["embeds"] = embeds;
        if (result.Count == 0) return null;

        string username = Fill(template["username"], plain, 80);
        // Discord refuses the whole message for these names.
        if (username.Length > 0 && username.IndexOf("discord", StringComparison.OrdinalIgnoreCase) < 0 &&
            username.IndexOf("clyde", StringComparison.OrdinalIgnoreCase) < 0)
            result["username"] = username;
        Copy(template, result, "avatar_url");
        return result;
    }

    private static int Length(JToken? value) => ((string?)value)?.Length ?? 0;

    private static string Value(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? value) ? value : string.Empty;

    private static string Fill(JToken? template, IReadOnlyDictionary<string, string> values, int limit)
    {
        if (template == null) return string.Empty;
        // One pass: a player who types "{steam_id}" in chat gets exactly those characters.
        string result = Placeholder.Replace((string)template!, match => Value(values, match.Groups[1].Value)).Trim();
        if (result.Length <= limit) return result;
        int count = limit - 1;
        if (char.IsHighSurrogate(result[count - 1])) --count;
        return result.Substring(0, count) + "…";
    }

    private static void Set(JObject target, string key, string value)
    {
        if (value.Length > 0) target[key] = value;
    }

    private static void Copy(JObject source, JObject target, string key)
    {
        JToken? value = source[key];
        if (value != null) target[key] = value.DeepClone();
    }

    private static string Read(string path)
    {
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[MaximumFileBytes + 1];
        int count = 0, read;
        while (count < bytes.Length && (read = file.Read(bytes, count, bytes.Length - count)) > 0) count += read;
        if (count > MaximumFileBytes) throw new InvalidDataException("file exceeds 32 KiB");
        try { return new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('﻿'); }
        catch (DecoderFallbackException) { throw new InvalidDataException("file must be valid UTF-8"); }
    }

    // Strict on purpose: a misspelled key or placeholder is reported at load time
    // instead of surfacing later as a rejected or half-empty Discord message.
    private static JObject Parse(string text)
    {
        using JsonTextReader reader = new(new StringReader(text)) { DateParseHandling = DateParseHandling.None, MaxDepth = 8 };
        JObject root = JObject.Load(reader, new JsonLoadSettings
        {
            DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
        });
        while (reader.Read())
            if (reader.TokenType != JsonToken.Comment) throw new InvalidDataException("text follows the closing brace");

        Keys(root, "the top level", "content", "username", "avatar_url", "embeds");
        Text(root, "content");
        Text(root, "username");
        Url(root, "avatar_url");
        JToken? embeds = root["embeds"];
        if (embeds != null)
        {
            foreach (JObject embed in Objects(embeds, "embeds", 10))
            {
                Keys(embed, "an embed", "title", "description", "url", "color", "timestamp", "author",
                    "footer", "thumbnail", "image", "fields");
                Text(embed, "title");
                Text(embed, "description");
                Url(embed, "url");
                Color(embed);
                if (embed["timestamp"] != null && !IsString(embed["timestamp"], "{timestamp}"))
                    throw new InvalidDataException("timestamp must be \"{timestamp}\"");
                Child(embed, "author", "name", "url", "icon_url");
                Child(embed, "footer", "text", "icon_url");
                Child(embed, "thumbnail", "url");
                Child(embed, "image", "url");
                JToken? fields = embed["fields"];
                if (fields == null) continue;
                foreach (JObject field in Objects(fields, "fields", 25))
                {
                    Keys(field, "a field", "name", "value", "inline");
                    Text(field, "name");
                    Text(field, "value");
                    if (field["inline"] != null && field["inline"]!.Type != JTokenType.Boolean)
                        throw new InvalidDataException("inline must be true or false");
                }
            }
        }
        if (root["content"] == null && (embeds == null || !embeds.HasValues))
            throw new InvalidDataException("content or embeds is required");
        return root;
    }

    private static bool IsString(JToken? value, string expected) =>
        value?.Type == JTokenType.String && (string?)value == expected;

    private static void Keys(JObject value, string where, params string[] allowed)
    {
        foreach (JProperty property in value.Properties())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new InvalidDataException("unsupported key in " + where + "; allowed: " + string.Join(", ", allowed));
    }

    private static IEnumerable<JObject> Objects(JToken value, string name, int maximum)
    {
        if (value is not JArray array || array.Count > maximum || array.Any(item => item is not JObject))
            throw new InvalidDataException(name + " must be a list of at most " +
                maximum.ToString(CultureInfo.InvariantCulture) + " objects");
        return array.Cast<JObject>();
    }

    private static void Child(JObject parent, string name, params string[] allowed)
    {
        JToken? value = parent[name];
        if (value == null) return;
        if (value is not JObject child) throw new InvalidDataException(name + " must be an object");
        Keys(child, name, allowed);
        foreach (string key in allowed)
            if (key == "url" || key == "icon_url") Url(child, key);
            else Text(child, key);
    }

    private static void Text(JObject parent, string key)
    {
        JToken? value = parent[key];
        if (value == null) return;
        if (value.Type != JTokenType.String) throw new InvalidDataException(key + " must be text");
        foreach (Match match in Placeholder.Matches((string)value!))
            if (!Placeholders.Contains(match.Groups[1].Value))
                throw new InvalidDataException("unknown placeholder; available: {" + string.Join("}, {", Placeholders) + "}");
    }

    // Links are literal, so chat or character names can never choose a URL.
    private static void Url(JObject parent, string key)
    {
        JToken? value = parent[key];
        if (value == null) return;
        string url = value.Type == JTokenType.String ? (string)value! : string.Empty;
        if (url.Length > 2048 || url.IndexOfAny(new[] { '{', '}' }) >= 0 ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0)
            throw new InvalidDataException(key + " must be a plain https URL without placeholders");
    }

    private static void Color(JObject embed)
    {
        JToken? value = embed["color"];
        if (value == null) return;
        int color = -1;
        if (value.Type == JTokenType.Integer)
        {
            long number = value.Value<long>();
            if (number >= 0 && number <= 0xFFFFFF) color = (int)number;
        }
        else if (value.Type == JTokenType.String)
        {
            string hex = (string)value!;
            if (hex.Length == 7 && hex[0] == '#' &&
                int.TryParse(hex.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int parsed))
                color = parsed;
        }
        if (color < 0) throw new InvalidDataException("color must be \"#RRGGBB\" or a number up to 16777215");
        embed["color"] = color;
    }

    private sealed class Entry
    {
        internal Entry(string path, string text, JObject? template)
        { Path = path; Text = text; Template = template; }
        internal string Path { get; }
        internal string Text { get; }
        internal JObject? Template { get; }
    }
}
