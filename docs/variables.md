# Variables and extraction
Use Job editor > Variables. Names are case-sensitive and references use {name}. Values and source URLs may reference other variables; circular definitions fail.

| Type | Extraction |
|---|---|
| Textual Content | Literal or nested values |
| URL (start/end) | Content between two markers |
| URL (Regular Expression) | Regex match or first successful capture group |
| CSS selector | First matching HTML element's text or attribute |
| JSONPath | First matching token in valid JSON |

Configure a source URL, Load, inspect the result, then Apply variables. Find searches within the preview; Go to match locates the current match.

Open **Request...** next to the variable source URL to choose GET or POST, specify per-variable headers, and edit a POST body as form fields, JSON, or raw text. Header values and body content may contain variable references. Form POST data from older jobs is preserved. JSON must be valid after variable expansion. POST is not automatically retried.

Use **Paste cURL...** to populate a request copied from browser developer tools or another variable. **Copy cURL** copies the current draft URL, method, headers and body, including unexpanded variable references. Ketarin parses supported request options without executing the command or reading files. Literal credential and HTTP-managed headers are omitted; simple credential variable references are preserved. Review the URL and body for temporary tokens before sharing. Manually entered headers are part of the job definition and may be exported; sensitive literal headers require confirmation and can only be sent over HTTPS. Custom headers are not forwarded to a different origin, and custom POST bodies cannot follow body-preserving redirects to another origin.

The same request editor supports ordinary HTTP and WebView2 retrieval. Enable Render with WebView2 to use its shared browser session, including cookies. Custom headers and POST bodies are restricted to their starting origin; use the final URL directly if cross-origin navigation is blocked. JSON responses are returned as JSON instead of the browser HTML viewer. Browser preview explicitly asks before sending a POST again. Request diagnostics log methods, timing, response status and redirects, not headers or bodies.

For a title Release v2.14.0, use Release v([\d.]+). The Match field selects the occurrence (1 = first; 3 = third). RTL counts matches from right to left. Leave Match blank to use 1. Requesting an unavailable match reports an extraction error. Highlight the desired value in loaded source and use the regex suggestion context menu; review the generated pattern against future versions.

| Match | Selection |
|---|---|
| `h` / `highest` | Greatest numeric version |
| `l` / `lowest` | Smallest numeric version |
| `n` / `newest` | Most recent date |
| `o` / `oldest` | Earliest date |

The regex must capture the complete version or date. Date comparison recognizes ISO, compact dates (e.g. 20261227 or 20261227_103000), English month names, RFC dates, and unambiguous numeric day/month formats. For dates such as 01/02/2026, specify the order explicitly with `n:dd/MM/yyyy` or `o:MM/dd/yyyy`. Use `n:unix` for Unix seconds and `n:unixms` for milliseconds; custom formats use invariant .NET date/time syntax. Offset-bearing dates are compared chronologically; dates without an offset use UTC. Invalid or ambiguous captures report errors rather than silently choosing a date.

Global Settings > Downloads > Cache fetched pages is enabled by default. It reuses matching GET responses during a job run and within a variable editor session, without saving pages to disk. Load always requests a fresh response; POST requests are not cached.

JSON API example:
    
    {"tag_name":"v2.14.0","assets":[{"name":"tool-x64.zip","url":"https://example.org/tool-x64.zip"}]}

Use $.tag_name, $.assets[0].url or $.assets[?(@.name =~ /x64/)].url. Strings are returned without JSON quotes. A page containing HTML rather than JSON raises an invalid-JSON error.

CSS: for an anchor with class download, use a.download and attribute href (blank means element text). Combine relative URLs with the site base if necessary. The parser supports common tags, IDs, classes, attribute tests, descendant and child selectors and first-child/last-child/numeric nth-child, but is not a full browser CSS engine.

New definitions of previousversion, previousfile and downloadedversion are reserved; existing imported definitions can retain legacy behavior. Native version-producing sources supply their own version. See [reference](variable-reference.md) and [scope](profiles.md).

Use Insert, F2 or Delete in the variable list to add, rename or remove a variable. These are also available in its right-click menu; edits remain in the draft until Apply.
