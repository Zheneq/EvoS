using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.Proxy;
using EvoS.Framework;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network;
using EvoS.Framework.Network.Static;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace CentralServer.LobbyServer.Utils
{
    public static class LobbyServerUtils
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(LobbyServerUtils));

        private static readonly ConcurrentDictionary<IPAddress, bool> _reportedMissingForwardedFor = new();
        
        public static long ResolveAccountId(long accountId, string handle)
        {
            if (accountId != 0)
            {
                return accountId;
            }

            return ResolveAccountId(handle);
        }

        public static long ResolveAccountId(string handle)
        {
            string username = ExtractUsername(handle);
            LoginDao.LoginEntry loginEntry = DB.Get().LoginDao.Find(username.ToLower());
            return loginEntry?.AccountId ?? 0;
        }

        // The user name part of a handle ("name#123"); a handle with no number is the user name
        public static string ExtractUsername(string handle)
        {
            int hashPos = handle.IndexOf('#');
            return hashPos >= 0
                ? handle.Substring(0, hashPos)
                : handle;
        }

        public static string GetHandle(long accountId)
        {
            return DB.Get().AccountDao.GetAccount(accountId)?.Handle ?? "UNKNOWN";
        }

        public static string GetUserName(long accountId)
        {
            return DB.Get().AccountDao.GetAccount(accountId)?.UserName ?? "UNKNOWN";
        }

        public static string GetHandleForLog(long accountId)
        {
            PersistedAccountData account = DB.Get().AccountDao.GetAccount(accountId);
            return account is not null ? $"{account.UserName}#{accountId}" : "UNKNOWN";
        }

        /**
         * Get the actual ip address of the client, taking all configured proxy servers into account
         */
        public static IPAddress GetActualClientIpAddress(HttpContext context)
        {
            var proxies = ProxyConfiguration.GetProxies()?.Keys;
            IPAddress ipAddress = GetRealRemoteIpAddress(context);
            if (ipAddress is null)
            {
                log.Error("Remote IP address is not detected!");
                return null;
            }

            if (proxies is not null && proxies.Contains(ipAddress))
            {
                if (!context.Request.Headers.TryGetValue("X-Forwarded-For", out StringValues forwardedFor))
                {
                    LogMissingForwardedForOnce(ipAddress);
                    return ipAddress;
                }
                string forwardedForString = forwardedFor.ToString();
                if (string.IsNullOrWhiteSpace(forwardedForString))
                {
                    LogMissingForwardedForOnce(ipAddress);
                    return ipAddress;
                }
                log.Debug($"Proxy {ipAddress} has set forwarded-for header to {forwardedForString}");

                string clientIpString = forwardedForString
                    .Split(',')
                    .Select(s => s.Trim())
                    .LastOrDefault();
                if (!IPAddress.TryParse(clientIpString, out ipAddress))
                {
                    log.Error($"Proxy {ipAddress} has set invalid forwarded-for header: {forwardedForString}");
                }
            }

            return ipAddress;
        }

        private static void LogMissingForwardedForOnce(IPAddress ipAddress)
        {
            if (_reportedMissingForwardedFor.TryAdd(ipAddress, true))
            {
                log.Error($"Proxy {ipAddress} has not set forwarded-for header!");
            }
        }

        /**
         * Get the ip address request is coming from, according to local reverse proxy (if it exists)
         */
        private static IPAddress GetRealRemoteIpAddress(Func<string, string> requestHeaders, IPAddress requestAddress)
        {
            var headerName = EvosConfiguration.GetClientIpHeader();
            if (!headerName.IsNullOrEmpty())
            {
                var headerValue = requestHeaders.Invoke(headerName);
                if (headerValue is null)
                {
                    log.Error($"Expected header {headerName} not present!");
                }
                else if (!IPAddress.TryParse(headerValue, out var ipAddress))
                {
                    log.Error($"Header {headerName} has incorrect value {headerValue}!");
                }
                else
                {
                    return ipAddress;
                }
            }

            return requestAddress;
        }

        private static IPAddress GetRealRemoteIpAddress(HttpContext context)
        {
            return GetRealRemoteIpAddress(
                key => context.Request.Headers[key],
                context.Connection.RemoteIpAddress);
        }

        public static ProxyConfiguration.Proxy DetectProxy(HttpContext context)
        {
            return DetectProxy(GetRealRemoteIpAddress(context));
        }

        private static ProxyConfiguration.Proxy DetectProxy(IPAddress clientIpAddress)
        {
            log.Info($"Connecting from {clientIpAddress}");
            
            ProxyConfiguration.Proxy proxy = null;
            if (clientIpAddress is not null)
            {
                ProxyConfiguration.GetProxies()?.TryGetValue(clientIpAddress, out proxy);
            }

            return proxy;
        }

        public static bool IsVanilla(long accountId)
        {
            return SessionManager.GetSessionInfo(accountId)?.ProtocolVersion == ProtocolVersion.VANILLA;
        }

        public static string FormatMatchmakingGroups(
            IEnumerable<Matchmaker.MatchmakingGroup> queuedGroups,
            bool listHandles,
            DateTime? nowForQueueTime)
        {
            return string.Join(
                ", ",
                queuedGroups
                    .GroupBy(g => g.GroupID)
                    .Select(kv =>
                    {
                        List<Matchmaker.MatchmakingGroup> allSubTypes = kv.OrderBy(g => g.Slots).ToList();
                        Matchmaker.MatchmakingGroup group = allSubTypes.First();

                        string players = $"{group.Players}";
                        if (listHandles)
                        {
                            players = $"[{string.Join(
                                ", ",
                                GroupManager
                                    .GetGroupMembers(group.GroupID)
                                    .Select(GetHandle)
                            )}]";
                        }
                        
                        string slots = "";
                        if (allSubTypes.Count > 1 || group.Players != group.Slots)
                        {
                            slots = $" <{string.Join("/", allSubTypes.Select(g => g.Slots))} slots>";
                        }

                        string queueTime = "";
                        if (nowForQueueTime != null)
                        {
                            TimeSpan groupQueueTime = (DateTime)nowForQueueTime - group.QueueTime;
                            queueTime = $" ({groupQueueTime.FormatMinutesSeconds()})";
                        }

                        return players + slots + queueTime;
                    }));
        }
    }
}