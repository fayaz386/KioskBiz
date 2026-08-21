using System;
using System.Collections.Generic;
using System.Linq;
using KioskBiz.Models;

namespace KioskBiz.Services
{
    public class FilterResult
    {
        public bool IsBlocked { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string BlockedRule { get; set; } = string.Empty;
    }

    public class WebFilterEngine
    {
        private static readonly HashSet<string> AdultKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "xxx", "porn", "porno", "sex", "adult", "erotic", "nsfw", "xvideo",
            "redtube", "youporn", "xhamster", "strip", "nude", "playboy", "hentai",
            "gambling", "casino", "betting", "poker", "slotmachine", "torrent",
            "piratebay", "warez", "crack", "keygen"
        };

        public FilterResult EvaluateUrl(string url, AppSettings settings)
        {
            if (!settings.FilterEnabled || string.IsNullOrWhiteSpace(url))
            {
                return new FilterResult { IsBlocked = false };
            }

            if (settings.BlockDriveAccess)
            {
                string urlLower = url.Trim().ToLowerInvariant();
                if (urlLower.StartsWith("file:") || 
                    urlLower.StartsWith("shell:") || 
                    urlLower.StartsWith("\\\\") || 
                    urlLower.StartsWith("chrome:") || 
                    urlLower.StartsWith("edge:") || 
                    urlLower.StartsWith("about:downloads") || 
                    urlLower.StartsWith("about:flags") || 
                    (urlLower.Length >= 2 && urlLower[1] == ':'))
                {
                    return new FilterResult
                    {
                        IsBlocked = true,
                        Reason = "Access to local & network drives is restricted on this business center kiosk.",
                        BlockedRule = url
                    };
                }
            }

            try
            {
                Uri uri = new Uri(url);

                // Allow local or system navigation schemes if not drive blocked
                if (uri.Scheme == "about" || uri.Scheme == "data")
                {
                    return new FilterResult { IsBlocked = false };
                }

                string host = uri.Host.ToLowerInvariant();
                string absolutePathAndQuery = uri.PathAndQuery.ToLowerInvariant();
                string fullUrlLower = url.ToLowerInvariant();

                // 1. Check Domain Blocklist
                if (settings.BlockedDomains != null)
                {
                    foreach (var domain in settings.BlockedDomains)
                    {
                        if (string.IsNullOrWhiteSpace(domain)) continue;
                        string cleanDomain = domain.Trim().ToLowerInvariant();

                        if (host == cleanDomain || host.EndsWith("." + cleanDomain))
                        {
                            return new FilterResult
                            {
                                IsBlocked = true,
                                Reason = "Website domain is restricted by administrator policy.",
                                BlockedRule = cleanDomain
                            };
                        }
                    }
                }

                // 2. Check Custom Blocked Keywords
                if (settings.BlockedKeywords != null)
                {
                    foreach (var keyword in settings.BlockedKeywords)
                    {
                        if (string.IsNullOrWhiteSpace(keyword)) continue;
                        string cleanKeyword = keyword.Trim().ToLowerInvariant();

                        if (fullUrlLower.Contains(cleanKeyword))
                        {
                            return new FilterResult
                            {
                                IsBlocked = true,
                                Reason = $"Search term or URL path contains restricted keyword: '{cleanKeyword}'.",
                                BlockedRule = cleanKeyword
                            };
                        }
                    }
                }

                // 3. Check Adult Content Filter Presets
                if (settings.BlockAdultContent)
                {
                    foreach (var adultKeyword in AdultKeywords)
                    {
                        // Match domain or query parameters
                        if (host.Contains(adultKeyword) || absolutePathAndQuery.Contains(adultKeyword))
                        {
                            return new FilterResult
                            {
                                IsBlocked = true,
                                Reason = "Page blocked by Adult Content Safety Filter.",
                                BlockedRule = adultKeyword
                            };
                        }
                    }
                }
            }
            catch
            {
                // If URI parsing fails, ignore non-standard URLs
            }

            return new FilterResult { IsBlocked = false };
        }

        public string GetBlockedPageHtml(string targetUrl, string reason, string rule)
        {
            return $@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'>
    <title>Access Restricted</title>
    <style>
        body {{
            font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif;
            background-color: #f4f6f9;
            color: #333;
            display: flex;
            align-items: center;
            justify-content: center;
            height: 100vh;
            margin: 0;
        }}
        .container {{
            background: white;
            padding: 40px 50px;
            border-radius: 12px;
            box-shadow: 0 10px 25px rgba(0,0,0,0.1);
            max-width: 550px;
            text-align: center;
            border-top: 6px solid #d9534f;
        }}
        .icon {{
            font-size: 64px;
            color: #d9534f;
            margin-bottom: 20px;
        }}
        h1 {{
            font-size: 26px;
            margin-bottom: 10px;
            color: #1a252f;
        }}
        p {{
            color: #666;
            font-size: 15px;
            line-height: 1.5;
            margin-bottom: 20px;
        }}
        .details {{
            background: #f8d7da;
            color: #721c24;
            padding: 12px 16px;
            border-radius: 6px;
            font-size: 13px;
            margin-bottom: 25px;
            text-align: left;
            word-break: break-all;
        }}
        .btn {{
            background-color: #007bff;
            color: white;
            padding: 10px 24px;
            border: none;
            border-radius: 6px;
            font-size: 14px;
            cursor: pointer;
            text-decoration: none;
            display: inline-block;
            font-weight: 600;
        }}
        .btn:hover {{
            background-color: #0056b3;
        }}
    </style>
</head>
<body>
    <div class='container'>
        <div class='icon'>&#9888;</div>
        <h1>Access Restricted</h1>
        <p>This web page or term is restricted on this business center workstation.</p>
        <div class='details'>
            <strong>URL:</strong> {System.Net.WebUtility.HtmlEncode(targetUrl)}<br/>
            <strong>Reason:</strong> {System.Net.WebUtility.HtmlEncode(reason)}
        </div>
        <button class='btn' onclick='window.history.back()'>&larr; Go Back</button>
    </div>
</body>
</html>";
        }
    }
}
