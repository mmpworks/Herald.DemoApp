using System.Collections.Generic;
using System.Text;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Renders a message template's <c>{Name}</c> tokens by substituting matching
/// property values. Used by decoders whose format carries the TEMPLATE plus flat
/// properties but no pre-rendered message (CLEF idiomatically omits <c>@m</c>).
/// The substitution recovers the human-readable message the feed displays.
/// </summary>
/// <remarks>
/// Deliberately minimal: it handles the <c>{Name}</c> form Serilog/CLEF emit
/// (optionally with a <c>{@Name}</c> / <c>{$Name}</c> destructure/stringify
/// sigil). It is NOT a full Serilog template engine — alignment and format
/// specifiers (<c>{Count,5:000}</c>) are out of scope, since the ingest decoders
/// only need to reconstruct the plain message from the canonical token set. An
/// unmatched token is left verbatim so a partial property set never loses text.
/// </remarks>
internal static class TemplateRenderer
{
    public static string Render(string template, IReadOnlyList<LogProperty> properties)
    {
        if (string.IsNullOrEmpty(template) || template.IndexOf('{') < 0 || properties.Count == 0)
        {
            return template;
        }

        var sb = new StringBuilder(template.Length + 16);
        var i = 0;
        var n = template.Length;
        while (i < n)
        {
            var c = template[i];
            if (c != '{')
            {
                sb.Append(c);
                i++;
                continue;
            }

            var close = template.IndexOf('}', i + 1);
            if (close < 0)
            {
                // Unterminated brace — emit the rest verbatim.
                sb.Append(template, i, n - i);
                break;
            }

            var token = template[(i + 1)..close];
            sb.Append(ResolveToken(token, properties));
            i = close + 1;
        }
        return sb.ToString();
    }

    // Resolves one token to its property value's string form, or re-emits the
    // token verbatim (braces included) when no property matches.
    private static string ResolveToken(string token, IReadOnlyList<LogProperty> properties)
    {
        // Strip a leading destructure (@) / stringify ($) sigil before matching.
        var name = token.Length > 0 && (token[0] == '@' || token[0] == '$') ? token[1..] : token;
        foreach (var p in properties)
        {
            if (p.Name == name)
            {
                return p.Value?.ToString() ?? "";
            }
        }
        return "{" + token + "}";
    }
}
