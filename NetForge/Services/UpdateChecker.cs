using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Net.Http;
using System.Threading.Tasks;

namespace NETFORGE;

public enum UpdateStatus { UpToDate, Available, Error }

/// <summary>Outcome of one update check. <see cref="Message"/> is ready to show; the other fields are only set when they apply.</summary>
public sealed record UpdateResult(UpdateStatus Status, string Message, string? LatestVersion = null, string? ReleaseUrl = null);

/// <summary>
/// "Check for updates": ONE web request to GitHub, and only when the person presses the button.
/// Nothing calls this on start-up or on a timer. It only reads the public "latest release" of this project
/// and never downloads or installs anything. It never throws.
/// </summary>
public static class UpdateChecker
{
    public const string Owner = "dev-fahim-code";
    public const string Repo = "NETFORGE";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static async Task<UpdateResult> CheckAsync(string currentVersion)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest");
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("NETFORGE", currentVersion));   // GitHub refuses requests without a User-Agent
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            AppLog.Info("Update check requested by the user.");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(UpdateStatus.Error, "No release has been published on GitHub yet, so there is nothing to compare with.");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return new(UpdateStatus.Error, "GitHub is limiting requests from your network right now. Try again in a while.");
            if (!response.IsSuccessStatusCode)
                return new(UpdateStatus.Error, $"GitHub answered with an error (HTTP {(int)response.StatusCode}). Try again later.");

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;
            string? tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            string? url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;

            bool? newer = ReleaseVersion.IsNewer(tag, currentVersion);
            if (newer is null)
                return new(UpdateStatus.Error, $"The latest release is tagged '{tag}', which is not a version number NETFORGE can compare.");

            string shown = tag!.Trim().TrimStart('v', 'V');
            if (newer == true)
                return new(UpdateStatus.Available, $"A newer version is available: {shown} (you have {currentVersion}).", shown, IsTrustedReleaseUrl(url) ? url : null);
            return new(UpdateStatus.UpToDate, $"You are up to date. NETFORGE {currentVersion} is the latest release.", shown, IsTrustedReleaseUrl(url) ? url : null);
        }
        catch (TaskCanceledException)
        {
            return new(UpdateStatus.Error, "GitHub did not answer in time. Check your internet connection and try again.");
        }
        catch (HttpRequestException ex)
        {
            AppLog.Error("Update check: " + ex.Message);
            return new(UpdateStatus.Error, "Could not reach GitHub. Check your internet connection, firewall or VPN and try again.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            AppLog.Error("Update check: " + ex.Message);
            return new(UpdateStatus.Error, "GitHub sent an answer NETFORGE could not read.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Update check: " + ex);
            return new(UpdateStatus.Error, "The update check failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Only a page of this project on github.com is ever opened from a release answer, so a changed or odd answer
    /// can never make NETFORGE open some other address.
    /// </summary>
    public static bool IsTrustedReleaseUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith($"/{Owner}/{Repo}/", StringComparison.OrdinalIgnoreCase);
}
