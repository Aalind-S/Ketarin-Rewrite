#nullable enable
using System.Net;
using System.Text.Json;
using Ketarin;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
var old = ReleaseVersion.Parse("1.0.0-rc.99");
var next = ReleaseVersion.Parse("v1.0.0-rc.100");
var stable = ReleaseVersion.Parse("1.0.0");
Check(next.CompareTo(old) > 0 && stable.CompareTo(next) > 0 && ReleaseVersion.Parse("1.10.0").CompareTo(ReleaseVersion.Parse("1.9.9")) > 0, "Numeric ordering");
var date = new DateTimeOffset(2028, 1, 31, 0, 0, 0, TimeSpan.Zero);
foreach (var (frequency, due) in new[] { (0, date.AddDays(1)), (1, date.AddDays(7)), (2, date.AddDays(29)) })
    Check(ApplicationUpdates.Due(null, date, frequency) && !ApplicationUpdates.Due(date, due.AddTicks(-1), frequency)
        && ApplicationUpdates.Due(date, due, frequency), "Schedule");

object Row(string tag, bool preview = false, bool draft = false, bool published = true) =>
    new { tag_name = tag, prerelease = preview, draft, published_at = published ? date.ToString("O") : null, body = "Notes" };
var page = JsonSerializer.Serialize(new[] { Row("v1.0.0-rc.100", true), Row("v1.0.0-rc.99", true),
    Row("v0.9.0"), Row("v2.0.0", draft: true), Row("v3.0.0", published: false), Row("v9.0.0-dev"), Row("nightly") });
HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
async Task<ApplicationRelease?> Read(bool rc, params HttpResponseMessage[] responses)
{
    using var client = new HttpClient(new Fake(responses));
    return await ApplicationUpdates.LatestAsync(client, rc, default);
}
var release = await Read(true, Json(page));
Check(release is { Tag: "v1.0.0-rc.100", Notes: "Notes" } && (await Read(false, Json(page)))?.Tag == "v0.9.0", "Channels");
Check(!ApplicationUpdates.Offer(release, stable, null, true) && !ApplicationUpdates.Offer(release, next, null, true)
    && !ApplicationUpdates.Offer(release, old, release!.Tag, false) && ApplicationUpdates.Offer(release, old, release.Tag, true), "Skip and downgrade");
Check((await Read(true, Json(JsonSerializer.Serialize(Enumerable.Repeat(Row("v1.0.0-rc.100", true), 100))),
    Json(JsonSerializer.Serialize(new[] { Row("v1.0.0") }))))?.Tag == "v1.0.0", "Pagination and stable promotion");
HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };
Check(await Read(false, Redirect("?page=1"), Json("[]")) is null, "Local redirect");
foreach (var responses in new HttpResponseMessage[][] { [], [new(HttpStatusCode.TooManyRequests)],
    [Json("{")], [Json("[{}]")], [Redirect("https://example.com/"), Json(page)] })
{
    try { await Read(true, responses); }
    catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException) { continue; }
    throw new Exception("Invalid response accepted");
}
Console.WriteLine("Application updates passed");

sealed class Fake(HttpResponseMessage[] responses) : HttpMessageHandler
{
    private int index;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri?.Host != "api.github.com" || request.Headers.Authorization != null || !request.Headers.UserAgent.Any())
            throw new Exception("Unexpected destination or credentials");
        if (index == responses.Length) throw new HttpRequestException("Offline");
        return Task.FromResult(responses[index++]);
    }
}
