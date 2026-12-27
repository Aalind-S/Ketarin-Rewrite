using System.Net.Http;

// Snapshot the already-validated, expanded request before passing it to the UI dispatcher.
internal sealed record BrowserVariableRequest(Uri Url, string Method, byte[]? Body, IReadOnlyList<RequestHeader> Headers)
{
    internal bool IsPost => Method == "POST";
    internal bool Scoped => IsPost || Headers.Count != 0;
    internal bool AllowsNavigation(Uri target) => !Scoped ||
        target.Scheme == Url.Scheme && target.IdnHost.Equals(Url.IdnHost, StringComparison.OrdinalIgnoreCase) && target.Port == Url.Port;

    internal static async Task<BrowserVariableRequest> FromAsync(HttpRequestMessage request, CancellationToken token)
    {
        var headers = request.Headers.Select(h => new RequestHeader(h.Key, string.Join(", ", h.Value))).ToList();
        if (request.Content?.Headers.ContentType is { } type) headers.Add(new("Content-Type", type.ToString()));
        if (headers.Any(h => VariableHttpRequest.BlockedHeader(h.Name) || h.Value.Any(c => char.IsControl(c) && c != '\t')))
            throw new InvalidDataException("Browser request contains an invalid or managed header.");
        return new(request.RequestUri!, request.Method.Method,
            request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(token), headers);
    }
}
