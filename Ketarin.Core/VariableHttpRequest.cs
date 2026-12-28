using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal sealed record RequestHeader(string Name, string Value);

internal sealed record VariableHttpRequest(string Method, string BodyType, string Body, IReadOnlyList<RequestHeader> Headers)
{
    internal static readonly HttpRequestOptionsKey<bool> ScopedRequest = new("Ketarin.VariableCustomRequest");
    internal bool IsPost => Method == "POST";
    internal bool IsCustom => Headers.Count != 0 || IsPost && BodyType != "Form";
    internal static VariableHttpRequest Read(XElement variable)
    {
        var request = variable.Element("HttpRequest");
        var form = (string?)variable.Element("PostData") ?? "";
        var method = (string?)request?.Element("Method") ?? (JobVariables.ParsePostFields(form).Length > 0 ? "POST" : "GET");
        var type = (string?)request?.Element("BodyType") ?? "Form";
        var body = type == "Form" ? form : (string?)request?.Element("Body") ?? "";
        var headers = request?.Element("Headers")?.Elements("Header")
            .Select(h => new RequestHeader((string?)h.Attribute("name") ?? "", h.Value)).ToArray() ?? [];
        return new(method, type, body, headers);
    }

    internal string Fingerprint => new XElement("Request", new XElement("Method", Method),
        new XElement("BodyType", BodyType), new XElement("Body", Body),
        new XElement("Headers", Headers.Select(h => new XElement("Header", new XAttribute("name", h.Name), h.Value))))
        .ToString(SaveOptions.DisableFormatting);

    internal void Write(XElement variable)
    {
        Validate();
        variable.SetElementValue("PostData", IsPost && BodyType == "Form" ? Body : "");
        variable.Element("HttpRequest")?.Remove();
        if (Headers.Count == 0 && (!IsPost || BodyType == "Form" && JobVariables.ParsePostFields(Body).Length != 0))
            return;
        variable.Add(new XElement("HttpRequest",
            new XElement("Method", Method), new XElement("BodyType", IsPost ? BodyType : "Form"),
            IsPost && BodyType != "Form" ? new XElement("Body", Body) : null,
            Headers.Count == 0 ? null : new XElement("Headers",
                Headers.Select(h => new XElement("Header", new XAttribute("name", h.Name), h.Value)))));
    }

    internal void Validate()
    {
        if (Method is not ("GET" or "POST") || BodyType is not ("Form" or "JSON" or "Raw"))
            throw new InvalidDataException("Use GET or POST and a supported body type.");
        if (Headers.Count > 64 || Body.Length > 1_000_000)
            throw new InvalidDataException("Request settings are too large.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in Headers)
        {
            if (!Regex.IsMatch(header.Name, @"\A[!#$%&'*+.^_`|~0-9A-Za-z-]+\z") || header.Name.Length > 100
                || !names.Add(header.Name) || header.Value.Length > 16_384 || header.Value.Any(c => char.IsControl(c) && c != '\t'))
                throw new InvalidDataException("Request header names and values must be valid, unique and single-line.");
            if (BlockedHeader(header.Name))
                throw new InvalidDataException($"The {header.Name} header is managed by Ketarin or the HTTP client.");
            if (!IsPost && header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Content-Type requires a POST body.");
        }
    }

    internal static bool BlockedHeader(string name) => name.ToLowerInvariant() is
        "host" or "content-length" or "transfer-encoding" or "connection" or "proxy-connection"
        or "keep-alive" or "upgrade" or "te" or "trailer" or "expect" or "proxy-authorization"
        or "cookie" or "set-cookie" or "accept-encoding";
    internal static bool SensitiveHeader(string name) => Regex.IsMatch(name,
        @"authorization|cookie|token|secret|(?:api|access|subscription|private)[-_]?key|bearer|csrf|credential|password|session|signature", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

internal sealed record ImportedVariableRequest(string Url, VariableHttpRequest Request, int OmittedHeaders);

internal static class CurlRequestImport
{
    private static readonly Regex BodyMarker = new(@"\A# Ketarin body: (Form|JSON|Raw)(; default content type)?\r?\n", RegexOptions.CultureInvariant);

    // A credential reference can be shared between jobs without putting its value on the clipboard.
    private static bool SafeHeaderTemplate(string value) => Regex.IsMatch(value,
        @"\A(?:(?:Bearer|Basic) )?\{[a-zA-Z_][\w .+-]*\}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool OmitHeader(RequestHeader header) => VariableHttpRequest.BlockedHeader(header.Name) ||
        VariableHttpRequest.SensitiveHeader(header.Name) && !SafeHeaderTemplate(header.Value);

    private static string DefaultContentType(string bodyType) => bodyType switch
    {
        "JSON" => "application/json; charset=utf-8",
        "Raw" => "text/plain; charset=utf-8",
        _ => "application/x-www-form-urlencoded"
    };

    // Export a POSIX-shell quoted command. Do not resolve any variables or execute it.
    internal static (string Command, int OmittedHeaders) Copy(string url, VariableHttpRequest request)
    {
        request.Validate();
        ValidateUrl(url);
        static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var arguments = new List<string> { "curl", "--globoff", "--request", Quote(request.Method), "--url", Quote(url) };
        var omitted = 0;
        bool addedContentType = false;
        foreach (var header in request.Headers)
        {
            if (OmitHeader(header)) { omitted++; continue; }
            arguments.Add("--header"); arguments.Add(Quote(header.Name + ": " + header.Value));
        }
        if (request.IsPost)
        {
            if (request.BodyType != "Form" && !request.Headers.Any(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            {
                addedContentType = true;
                arguments.Add("--header"); arguments.Add(Quote("Content-Type: " + DefaultContentType(request.BodyType)));
            }
            arguments.Add("--data-raw"); arguments.Add(Quote(request.Body));
        }
        // The leading shell comment lets Ketarin preserve the selected body type and distinguish
        // an automatically added MIME header from a user-editable one on reimport.
        var marker = request.IsPost ? $"# Ketarin body: {request.BodyType}{(addedContentType ? "; default content type" : "")}\n" : "";
        var command = marker + string.Join(' ', arguments);
        if (command.Length > 1_500_000) throw new InvalidDataException("The cURL command is too large to copy.");
        return (command, omitted);
    }

    private static void ValidateUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Any(char.IsControl))
            throw new InvalidDataException("The request needs an HTTP(S) URL or a URL variable.");
        // Validate the URL skeleton, not the expanded value (which is checked before retrieval).
        var sample = JobVariables.Placeholder.Replace(url, match => match.Index == 0 ? "https://example.invalid" : "value");
        if (!Uri.TryCreate(sample, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0)
            throw new InvalidDataException("The request needs an HTTP(S) URL without embedded credentials.");
    }
    // Parse data only. Never invoke a shell, access a local file, or replay a command.
    internal static ImportedVariableRequest Parse(string command)
    {
        var marker = BodyMarker.Match(command);
        var words = Tokenize(marker.Success ? command[marker.Length..] : command);
        if (words.Count == 0 || !words[0].Equals("curl", StringComparison.OrdinalIgnoreCase)
            && !words[0].Equals("curl.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Paste one cURL command copied from developer tools.");
        string? url = null, method = null;
        var headers = new List<RequestHeader>();
        var body = new List<string>();
        int omitted = 0;
        for (var i = 1; i < words.Count; i++)
        {
            var w = words[i];
            // Chrome emits separate flag arguments. Also accept --option=value.
            string? inline = null;
            if (w.StartsWith("--", StringComparison.Ordinal) && w.IndexOf('=') is var at && at > 2)
            { inline = w[(at + 1)..]; w = w[..at]; }
            string Value() => inline ?? (++i < words.Count ? words[i] : throw new InvalidDataException("A cURL option is missing its value."));
            void Header(string value)
            {
                var split = value.IndexOf(':');
                if (split <= 0) throw new InvalidDataException("A cURL header must contain a name and value.");
                var name = value[..split].Trim();
                var header = new RequestHeader(name, value[(split + 1)..].Trim());
                if (OmitHeader(header)) { omitted++; return; }
                headers.RemoveAll(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                headers.Add(header);
            }
            switch (w)
            {
                case "-X": case "--request": method = Value().ToUpperInvariant(); break;
                case "-H": case "--header": Header(Value()); break;
                case "-A": case "--user-agent": Header("User-Agent: " + Value()); break;
                case "-e": case "--referer": Header("Referer: " + Value()); break;
                case "-b": case "--cookie": case "-u": case "--user": Value(); omitted++; break;
                case "-d": case "--data": case "--data-ascii": case "--data-binary": case "--data-raw":
                    var data = Value();
                    if (w != "--data-raw" && data.StartsWith('@')) throw new InvalidDataException("cURL file inputs are not supported.");
                    body.Add(data); break;
                case "--data-urlencode":
                    var field = Value();
                    if (!field.Contains('=') || field.StartsWith('@')) throw new InvalidDataException("Only name=value URL-encoded fields are supported.");
                    var pair = field.Split('=', 2); body.Add(System.Web.HttpUtility.UrlEncode(pair[0]) + "=" + System.Web.HttpUtility.UrlEncode(pair[1])); break;
                case "--url": if (url is not null) throw new InvalidDataException("Only one URL may be imported."); url = Value(); break;
                case "--globoff": case "-g": case "--compressed": case "-L": case "--location": case "-s": case "--silent": case "--show-error": break;
                default:
                    if (w.StartsWith('-') || url is not null || !Uri.TryCreate(w, UriKind.Absolute, out _))
                        throw new InvalidDataException("Unsupported cURL option or multiple requests. Import one GET or POST request.");
                    url = w; break;
            }
        }
        ValidateUrl(url);
        method ??= body.Count > 0 ? "POST" : "GET";
        if (method == "GET" && body.Count != 0) throw new InvalidDataException("GET requests with a body are not supported.");
        var mime = headers.FirstOrDefault(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value.Split(';')[0].Trim();
        var type = mime is null || mime.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) ? "Form"
            : mime.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase) ? "JSON" : "Raw";
        var combined = string.Join('&', body);
        if (type == "Form" && combined.Length > 0 && combined.Split('&').Any(part => !part.Contains('=')))
        {
            type = "Raw";
            if (mime is null) headers.Add(new RequestHeader("Content-Type", "application/x-www-form-urlencoded"));
        }
        if (marker.Success && method == "POST")
        {
            type = marker.Groups[1].Value;
            if (marker.Groups[2].Success)
                headers.RemoveAll(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && h.Value == DefaultContentType(type));
        }
        var request = new VariableHttpRequest(method, type, combined, headers);
        request.Validate();
        return new(url!, request, omitted);
    }

    private static List<string> Tokenize(string input)
    {
        if (input.Length > 1_500_000) throw new InvalidDataException("The cURL command is too large.");
        // Windows DevTools emits ^" and caret-newline, bash emits backslash-newline.
        if (Regex.IsMatch(input, @"\A\s*curl(?:\.exe)?(?:\s+[-A-Za-z0-9]+)*\s+\^""", RegexOptions.IgnoreCase))
        {
            input = input.Replace("^\r\n", "").Replace("^\n", "");
            var decoded = new StringBuilder();
            for (int i = 0; i < input.Length; i++)
                decoded.Append(input[i] == '^' && i + 1 < input.Length ? input[++i] : input[i]);
            input = decoded.ToString();
        }
        var output = new List<string>();
        var value = new StringBuilder();
        char quote = '\0';
        bool started = false;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if ((c == '\\' && quote != '\'' || c == '^' && quote == '\0') && i + 1 < input.Length)
            {
                if (input[i + 1] == '\n') { i++; continue; }
                if (input[i + 1] == '\r' && i + 2 < input.Length && input[i + 2] == '\n') { i += 2; continue; }
            }
            if (quote == '\0' && char.IsWhiteSpace(c))
            {
                if (started) { output.Add(value.ToString()); value.Clear(); started = false; }
                continue;
            }
            started = true;
            if (quote == '\0' && c is '\'' or '"') { quote = c; continue; }
            if (quote != '\0' && c == quote) { quote = '\0'; continue; }
            if (c == '\\' && quote != '\'' && i + 1 < input.Length
                && (quote == '\0' || input[i + 1] is '"' or '\\'))
            { value.Append(input[++i]); continue; }
            value.Append(c);
        }
        if (quote != '\0') throw new InvalidDataException("The pasted cURL command contains an unclosed quote.");
        if (started) output.Add(value.ToString());
        return output;
    }
}
