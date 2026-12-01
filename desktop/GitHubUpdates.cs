using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static class GitHubUpdates
{
    internal const string Repository = "technicallyalex/signal-loop";
    private const string Api = "https://api.github.com/repos/" + Repository + "/releases";
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Signal Loop");
    private static readonly string TokenFile = Path.Combine(DataFolder, "github-access.bin");
    private static readonly Regex ReleaseTag = new Regex(@"^v(?<version>[0-9]+\.[0-9]+\.[0-9]+)(?:-rc\.[1-9][0-9]*)?$");

    internal static bool HasAccess { get { return File.Exists(TokenFile); } }

    internal static void SaveToken(string token)
    {
        if (!Regex.IsMatch(token ?? "", @"\Agithub_pat_[A-Za-z0-9_]+\z"))
            throw new ArgumentException("Enter a fine-grained GitHub access token.");
        var bytes = Encoding.UTF8.GetBytes(token);
        try
        {
            Directory.CreateDirectory(DataFolder);
            string temporary = TokenFile + ".new";
            try
            {
                File.WriteAllBytes(temporary, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
                if (File.Exists(TokenFile)) File.Replace(temporary, TokenFile, null);
                else File.Move(temporary, TokenFile);
            }
            finally { File.Delete(temporary); }
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    internal static void ForgetToken() { File.Delete(TokenFile); }

    internal static string ReadToken()
    {
        if (!HasAccess) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("Windows couldn’t read your saved GitHub access. Add your token again.");
        }
    }

    private sealed class Release
    {
        public string tag_name { get; set; }
        public bool draft { get; set; }
        public Asset[] assets { get; set; }
    }

    private sealed class Asset
    {
        public long id { get; set; }
        public string name { get; set; }
        public string state { get; set; }
    }

    internal static ReleaseUpdates.Candidate Find(string token, Version installed)
    {
        using (var response = Open(new Uri(Api + "?per_page=30"), token, false))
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
                Version = version, InstallerAsset = installer.id, ChecksumAsset = checksum.id
            };
        }
        return latest;
    }

    private static bool IsUploaded(Asset asset, string name)
    {
        return asset != null && asset.id > 0 && asset.state == "uploaded" && asset.name == name;
    }

    private static string InstallerName(Version version) { return "SignalLoop-" + version + "-Setup.msi"; }

    internal static ReleaseUpdates.Candidate Download(ReleaseUpdates.Candidate update, string token)
    {
        if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("Add GitHub access before downloading this update.");
        string folder = Path.Combine(DataFolder, "Updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, InstallerName(update.Version));
        try
        {
            SaveAsset(update.ChecksumAsset, token, file + ".sha256", 4096);
            SaveAsset(update.InstallerAsset, token, file, 100 * 1024 * 1024);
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

    private static void SaveAsset(long id, string token, string file, int limit)
    {
        var url = new Uri(Api + "/assets/" + id.ToString(CultureInfo.InvariantCulture));
        using (var response = Open(url, token, true))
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

    private static HttpWebResponse Open(Uri url, string token, bool binary)
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        for (int redirects = 0; redirects < 5; redirects++)
        {
            if (url.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("GitHub redirected the update to an insecure address.");
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.Timeout = 12000;
            request.ReadWriteTimeout = 12000;
            request.UserAgent = "SignalLoop-Windows";
            request.Accept = binary ? "application/octet-stream" : "application/vnd.github+json";
            if (url.Host == "api.github.com" && url.IsDefaultPort)
            {
                request.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
                request.Headers["X-GitHub-Api-Version"] = "2022-11-28";
            }
            HttpWebResponse response;
            try { response = (HttpWebResponse)request.GetResponse(); }
            catch (WebException error)
            {
                using (var failure = error.Response as HttpWebResponse)
                {
                    if (failure != null &&
                        (failure.StatusCode == HttpStatusCode.Unauthorized || failure.StatusCode == HttpStatusCode.NotFound ||
                        (failure.StatusCode == HttpStatusCode.Forbidden && failure.Headers["X-RateLimit-Remaining"] != "0")))
                        throw new InvalidOperationException("GitHub access was denied. Check your token and repository access.");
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
