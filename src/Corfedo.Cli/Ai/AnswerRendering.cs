using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Corfedo.Client.Models;

namespace Corfedo.Cli.Ai;

/// <summary>A <c>cite:</c> target of an answer resolved through its citation map.</summary>
internal sealed record RenderedCitation(string Key, int? Start, int? End, string Location, AiCitation Citation);

internal sealed record RenderedAnswer(string? Text, IReadOnlyList<RenderedCitation> Citations);

/// <summary>
/// Renders an answer's <c>cite:</c> links as locations. A link is <c>[label](cite:cN)</c> or <c>[label](cite:cN:S-E)</c>, or the same target
/// without a label as <c>[cite:cN]</c>; the map's key is <c>cN</c> and lines stay in the link. A labelled link becomes <c>label (location)</c>
/// and a bare one the location, where a location is <c>owner/repo/path:S-E</c>, <c>owner/repo/dir/</c>, <c>owner/repo</c>,
/// <c>owner/repo finding F</c> or <c>advisory A</c>. A link whose
/// key the map does not name keeps its label, and a bare one stays as written.
/// </summary>
internal static partial class AnswerRendering
{
    [GeneratedRegex(@"\[([^\[\]]*)\]\(\s*cite:([^\s)]*)\s*\)|\[cite:([^\s\]]*)\](?!\()", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"^(c[1-9][0-9]{0,8})(?::([1-9][0-9]{0,8})-([1-9][0-9]{0,8}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex Target();

    internal static RenderedAnswer Render(JsonElement? answer, IReadOnlyDictionary<string, AiCitation>? citations)
    {
        if (answer is not { } value || value.ValueKind == JsonValueKind.Null) return new(null, []);
        if (value.ValueKind != JsonValueKind.String) return new(value.GetRawText(), []);
        var resolved = new List<RenderedCitation>();
        var text = Link().Replace(value.GetString()!, match =>
        {
            var labelled = match.Groups[2].Success;
            var target = Target().Match(labelled ? match.Groups[2].Value : match.Groups[3].Value);
            if (!target.Success || citations?.GetValueOrDefault(target.Groups[1].Value) is not { } citation)
                return labelled ? match.Groups[1].Value : match.Value;
            int? start = target.Groups[2].Success ? int.Parse(target.Groups[2].Value, CultureInfo.InvariantCulture) : null;
            int? end = target.Groups[3].Success ? int.Parse(target.Groups[3].Value, CultureInfo.InvariantCulture) : null;
            if (end < start) return labelled ? match.Groups[1].Value : match.Value;
            var location = Location(citation, start, end);
            var key = target.Groups[1].Value;
            if (!resolved.Any(x => x.Key == key && x.Start == start && x.End == end)) resolved.Add(new(key, start, end, location, citation));
            return labelled && match.Groups[1].Value.Length > 0 ? $"{match.Groups[1].Value} ({location})" : location;
        });
        return new(text, resolved);
    }

    internal static string Location(AiCitation citation, int? start, int? end)
    {
        if (citation.Kind.Known == AiCitationKind.Advisory) return "advisory " + citation.Advisory;
        var name = citation.Repository?.Name;
        // A canonical name starts with its host, which the location omits.
        var repository = citation.Repository is not { } cited ? "repository"
            : name is null ? "repository " + cited.Id.ToString(CultureInfo.InvariantCulture)
            : name.IndexOf('/') is var slash and > 0 ? name[(slash + 1)..] : name;
        var path = (citation.Path ?? "").Trim('/');
        return citation.Kind.Known switch
        {
            AiCitationKind.File => $"{repository}/{path}" + (start is { } s ? $":{s}-{end}" : ""),
            AiCitationKind.Directory => path.Length == 0 ? repository + "/" : $"{repository}/{path}/",
            AiCitationKind.Finding => $"{repository} finding {citation.Finding}",
            _ => repository
        };
    }

    internal static void WriteCitations(Utf8JsonWriter json, IReadOnlyList<RenderedCitation> citations)
    {
        json.WriteStartArray("citations");
        foreach (var item in citations)
        {
            json.WriteStartObject();
            json.WriteString("key", item.Key);
            json.WriteString("location", item.Location);
            json.WriteString("kind", item.Citation.Kind.Label);
            json.WriteString("repository", item.Citation.Repository?.Name);
            json.WriteString("repositoryId", item.Citation.Repository?.Id.ToString(CultureInfo.InvariantCulture));
            json.WriteString("path", item.Citation.Path);
            json.WriteString("revision", item.Citation.Revision);
            json.WriteString("advisory", item.Citation.Advisory);
            json.WriteString("finding", item.Citation.Finding);
            if (item.Start is { } start)
            {
                json.WriteStartObject("lines");
                json.WriteNumber("start", start);
                json.WriteNumber("end", item.End!.Value);
                json.WriteEndObject();
            }
            else json.WriteNull("lines");
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }
}
