using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static class GitHubUpdates
{
    internal const string Repository = "technicallyalex/signal-loop";
    private const string Api = "https://api.github.com/repos/" + Repository + "/releases";
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Signal Loop");
    private static readonly Regex ReleaseTag = new Regex(@"^v(?<version>[0-9]+\.[0-9]+\.[0-9]+)(?:-rc\.[1-9][0-9]*)?$");

    private sealed class Release
    {
        public string tag_name { get; set; }
        public bool draft { get; set; }
        public Asset[] assets { get; set; }
    }

    private sealed class Asset
    {
        public string name { get; set; }
        public string state { get; set; }
    }

    internal static ReleaseUpdates.Candidate Find(Version installed)
    {
        using (var response = Open(new Uri(Api + "?per_page=30"), false))
        using (var data = new MemoryStream())
        {
            Copy(response, data, 2 * 1024 * 1024);
            try { return Select(Encoding.UTF8.GetString(data.ToArray()), installed); }
            catch (ArgumentException) { throw new InvalidDataException("GitHub returned an unreadable release list."); }
            catch (InvalidOperationException) { throw new InvalidDataException("GitHub returned an unreadable release list."); }
        }
    }

    internal static ReleaseUpdates.Candidate Select(string json, Version installed)
    {
        ReleaseUpdates.Candidate latest = null;
        var releases = new JavaScriptSerializer().Deserialize<Release[]>(json) ?? new Release[0];
        foreach (var release in releases)
        {
            if (release == null || release.draft || release.assets == null) continue;
            var match = ReleaseTag.Match(release.tag_name ?? "");
            Version version;
            if (!match.Success || !Version.TryParse(match.Groups["version"].Value, out version) ||
                version <= installed || (latest != null && version <= latest.Version)) continue;
            string name = InstallerName(version);
            var installer = Array.Find(release.assets, asset => IsUploaded(asset, name));
            var checksum = Array.Find(release.assets, asset => IsUploaded(asset, name + ".sha256"));
            if (installer == null || checksum == null) continue;
            latest = new ReleaseUpdates.Candidate {
                Version = version, ReleaseTag = release.tag_name
            };
        }
        return latest;
    }

    private static bool IsUploaded(Asset asset, string name)
    {
        return asset != null && asset.state == "uploaded" && asset.name == name;
    }

    private static string InstallerName(Version version) { return "SignalLoop-" + version + "-Setup.msi"; }

    internal static ReleaseUpdates.Candidate Download(ReleaseUpdates.Candidate update)
    {
        if (!ReleaseTag.IsMatch(update.ReleaseTag ?? ""))
            throw new InvalidDataException("The GitHub release tag is invalid.");
        string folder = Path.Combine(DataFolder, "Updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, InstallerName(update.Version));
        try
        {
            string release = "https://github.com/" + Repository + "/releases/download/" + update.ReleaseTag + "/";
            string name = InstallerName(update.Version);
            SaveAsset(new Uri(release + name + ".sha256"), file + ".sha256", 4096);
            SaveAsset(new Uri(release + name), file, 100 * 1024 * 1024);
            var verified = ReleaseUpdates.Validate(file);
            if (verified.Version != update.Version)
                throw new InvalidDataException("The installer version doesn’t match the GitHub release.");
            return verified;
        }
        catch
        {
            try
            {
                File.Delete(file);
                File.Delete(file + ".sha256");
                Directory.Delete(folder);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void SaveAsset(Uri url, string file, int limit)
    {
        using (var response = Open(url, true))
        using (var output = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            Copy(response, output, limit);
    }

    private static void Copy(HttpWebResponse response, Stream output, int limit)
    {
        using (var input = response.GetResponseStream())
        {
            var buffer = new byte[32768];
            int total = 0, read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > limit) throw new InvalidDataException("The GitHub update file exceeded its expected size.");
                output.Write(buffer, 0, read);
            }
        }
    }

    private static HttpWebResponse Open(Uri url, bool binary)
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        for (int redirects = 0; redirects < 5; redirects++)
        {
            if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort ||
                (binary ? url.Host != "github.com" && !url.Host.EndsWith(".githubusercontent.com", StringComparison.Ordinal)
                    : url.Host != "api.github.com"))
                throw new InvalidDataException("GitHub returned an unexpected update address.");
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.Timeout = 12000;
            request.ReadWriteTimeout = 12000;
            request.UserAgent = "SignalLoop-Windows";
            request.Accept = binary ? "application/octet-stream" : "application/vnd.github+json";
            if (!binary) request.Headers["X-GitHub-Api-Version"] = "2022-11-28";
            HttpWebResponse response;
            try { response = (HttpWebResponse)request.GetResponse(); }
            catch (WebException error)
            {
                using (var failure = error.Response as HttpWebResponse)
                {
                    if (failure != null && (failure.Headers["X-RateLimit-Remaining"] == "0" || (int)failure.StatusCode == 429))
                        throw new IOException("GitHub is limiting update checks. Try again later.");
                }
                throw new IOException("Signal Loop couldn’t reach the GitHub update feed. Try again later.");
            }
            int status = (int)response.StatusCode;
            if (status < 300 || status >= 400) return response;
            using (response)
            {
                var target = response.Headers[HttpResponseHeader.Location];
                if (!binary || string.IsNullOrEmpty(target) || !Uri.TryCreate(url, target, out url))
                    throw new InvalidDataException("GitHub returned an unexpected update address.");
            }
        }
        throw new InvalidDataException("GitHub returned too many update redirects.");
    }
}
