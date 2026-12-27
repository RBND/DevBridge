using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DevBridge.Core
{
    public sealed class SecurityCheckResult
    {
        public bool Allowed { get; }
        public int StatusCode { get; }
        public string ErrorCode { get; }

        private SecurityCheckResult(bool allowed, int statusCode, string errorCode)
        {
            Allowed = allowed;
            StatusCode = statusCode;
            ErrorCode = errorCode;
        }

        public static readonly SecurityCheckResult Ok = new SecurityCheckResult(true, 200, string.Empty);

        public static SecurityCheckResult Deny(int statusCode, string errorCode)
        {
            return new SecurityCheckResult(false, statusCode, errorCode);
        }
    }

    /// <summary>
    /// Security primitives for loopback HTTP protection: constant-time bearer auth,
    /// Host/Origin/Sec-Fetch-Site validation, HTTP method policy, and path sandboxing.
    /// </summary>
    public static class DevBridgeSecurity
    {
        public static string GenerateSessionToken()
        {
            byte[] buf = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(buf);
            }
            return Convert.ToBase64String(buf)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        public static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            byte[] ab = Encoding.UTF8.GetBytes(a);
            byte[] bb = Encoding.UTF8.GetBytes(b);
            int diff = ab.Length ^ bb.Length;
            int min = Math.Min(ab.Length, bb.Length);
            for (int i = 0; i < min; i++)
            {
                diff |= ab[i] ^ bb[i];
            }
            return diff == 0 && ab.Length > 0;
        }

        public static SecurityCheckResult ValidateRequestHeaders(
            string hostHeader,
            string originHeader,
            string secFetchSiteHeader,
            string authorizationHeader,
            int expectedPort,
            string expectedToken)
        {
            if (!IsValidHostHeader(hostHeader, expectedPort))
            {
                return SecurityCheckResult.Deny(403, "invalid_host");
            }

            if (!string.IsNullOrEmpty(originHeader))
            {
                return SecurityCheckResult.Deny(403, "browser_origin_blocked");
            }

            if (!string.IsNullOrEmpty(secFetchSiteHeader))
            {
                string sfs = secFetchSiteHeader.Trim();
                if (sfs.Equals("cross-site", StringComparison.OrdinalIgnoreCase)
                    || sfs.Equals("same-site", StringComparison.OrdinalIgnoreCase))
                {
                    return SecurityCheckResult.Deny(403, "sec_fetch_site_blocked");
                }
            }

            string presented = ExtractBearerToken(authorizationHeader);
            if (string.IsNullOrEmpty(presented) || !ConstantTimeEquals(presented, expectedToken))
            {
                return SecurityCheckResult.Deny(401, "unauthorized");
            }

            return SecurityCheckResult.Ok;
        }

        public static bool IsValidHostHeader(string hostHeader, int expectedPort)
        {
            if (string.IsNullOrWhiteSpace(hostHeader)) return false;
            string h = hostHeader.Trim();
            string expectedIpPort = "127.0.0.1:" + expectedPort;
            string expectedLocalPort = "localhost:" + expectedPort;
            return h.Equals(expectedIpPort, StringComparison.OrdinalIgnoreCase)
                || h.Equals(expectedLocalPort, StringComparison.OrdinalIgnoreCase);
        }

        public static string ExtractBearerToken(string authorizationHeader)
        {
            if (string.IsNullOrWhiteSpace(authorizationHeader)) return null;
            string h = authorizationHeader.Trim();
            const string prefix = "Bearer ";
            if (!h.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            string token = h.Substring(prefix.Length).Trim();
            return token.Length > 0 ? token : null;
        }

        public static bool IsMethodAllowed(string path, string method, out string requiredMethod)
        {
            requiredMethod = null;
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(method)) return false;
            string p = path.ToLowerInvariant();
            string m = method.ToUpperInvariant();

            if (p.StartsWith("/ext/", StringComparison.Ordinal))
            {
                return m == "GET" || m == "POST";
            }

            if (p.StartsWith("/job/", StringComparison.Ordinal))
            {
                if (p.EndsWith("/cancel", StringComparison.Ordinal))
                {
                    requiredMethod = "POST";
                    return m == "POST";
                }
                requiredMethod = "GET";
                return m == "GET";
            }

            switch (p)
            {
                case "/health":
                case "/state":
                case "/log":
                case "/mods":
                case "/harmony/patches":
                case "/xml":
                case "/localization":
                case "/entities":
                case "/raycast":
                case "/block":
                case "/scene/find":
                case "/player/inventory":
                case "/player/buffs":
                case "/ui":
                case "/perf":
                case "/net/packages":
                case "/net/stats":
                    requiredMethod = "GET";
                    return m == "GET";

                case "/continue":
                case "/connect":
                case "/spawn":
                case "/cmd":
                case "/teleport":
                case "/look":
                case "/move":
                case "/ui/click":
                case "/ui/input":
                case "/ui/open":
                case "/ui/close":
                case "/capture":
                case "/sequence":
                case "/wait":
                case "/xml/reload":
                case "/player/buff":
                case "/input/action":
                case "/bench":
                case "/disconnect":
                case "/quit":
                    requiredMethod = "POST";
                    return m == "POST";

                default:
                    return true; // let router return 404
            }
        }

        /// <summary>
        /// Applies readOnly and allowInput before a request is queued. allowConsole, allowConnect,
        /// allowXmlReload, allowFileWrite and allowExtensions are checked where they are used.
        /// </summary>
        public static bool IsActionPermitted(DevBridgeConfig config, string path, string method, out string errorCode)
        {
            errorCode = null;
            string p = (path ?? string.Empty).ToLowerInvariant();

            if (config.ReadOnly && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                switch (p)
                {
                    // /sequence still refuses console commands, because readOnly clears allowConsole.
                    case "/capture":
                    case "/sequence":
                    case "/wait":
                    case "/bench":
                        break;
                    default:
                        if (p.StartsWith("/job/", StringComparison.Ordinal)) break;
                        errorCode = "read_only";
                        return false;
                }
            }

            if (!config.AllowInput)
            {
                switch (p)
                {
                    case "/input/action":
                    case "/ui/click":
                    case "/ui/input":
                    case "/ui/open":
                    case "/ui/close":
                    case "/teleport":
                    case "/look":
                    case "/move":
                    case "/player/buff":
                        errorCode = "input_disabled";
                        return false;
                }
            }
            return true;
        }

        public static bool TryResolveOutputPath(
            string requestedPath,
            string sandboxDir,
            bool allowArbitraryPaths,
            out string resolvedPath,
            out string errorCode)
        {
            resolvedPath = null;
            errorCode = null;

            if (string.IsNullOrWhiteSpace(sandboxDir))
            {
                errorCode = "sandbox_unconfigured";
                return false;
            }

            if (string.IsNullOrWhiteSpace(requestedPath))
            {
                errorCode = "empty_path";
                return false;
            }

            if (requestedPath.IndexOf('\0') >= 0)
            {
                errorCode = "invalid_path";
                return false;
            }

            // Block raw ".." path segments even before normalization.
            string[] segments = requestedPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i] == "..")
                {
                    errorCode = "path_traversal_blocked";
                    return false;
                }
            }

            string fullSandbox;
            string fullTarget;
            try
            {
                fullSandbox = Path.GetFullPath(sandboxDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (Path.IsPathRooted(requestedPath))
                {
                    fullTarget = Path.GetFullPath(requestedPath);
                }
                else
                {
                    fullTarget = Path.GetFullPath(Path.Combine(fullSandbox, requestedPath));
                }
            }
            catch
            {
                errorCode = "invalid_path";
                return false;
            }

            if (!allowArbitraryPaths)
            {
                StringComparison cmp = (Environment.OSVersion.Platform == PlatformID.Unix || Environment.OSVersion.Platform == PlatformID.MacOSX)
                    ? StringComparison.Ordinal
                    : StringComparison.OrdinalIgnoreCase;

                string sandboxPrefix = fullSandbox + Path.DirectorySeparatorChar;
                bool isExactSandbox = fullTarget.Equals(fullSandbox, cmp);
                bool isInsideSandbox = fullTarget.StartsWith(sandboxPrefix, cmp);
                if (!isExactSandbox && !isInsideSandbox)
                {
                    errorCode = "path_outside_sandbox";
                    return false;
                }
            }

            resolvedPath = fullTarget;
            return true;
        }

        public static byte[] ReadBodyCapped(Stream input, int maxBytes, out bool tooLarge)
        {
            tooLarge = false;
            if (input == null) return Array.Empty<byte>();
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int total = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        tooLarge = true;
                        return null;
                    }
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }
    }
}
