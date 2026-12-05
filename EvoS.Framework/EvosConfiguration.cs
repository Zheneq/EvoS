using System;
using System.Collections.Generic;
using System.IO;
using CentralServer.LobbyServer.Config;
using EvoS.Framework.Auth;
using YamlDotNet.Serialization;
using EvoS.Framework.Misc;

namespace EvoS.Framework
{
    public class EvosConfiguration
    {
        public bool DevMode = false;
        public int DirectoryServerPort = 6050;
        public string LobbyServerAddress = "127.0.0.1";
        public int LobbyServerPort = 6060;
        // Websocket keep-alive interval (lobby and bridge)
        public TimeSpan LobbyServerTimeOut = TimeSpan.FromSeconds(10);
        // Game clients that do not answer a keep-alive ping within this time are disconnected (zero disables)
        public TimeSpan LobbyServerKeepAliveTimeout = TimeSpan.FromSeconds(10);
        // How long a login for an account that is already online waits for the old connection to drop (e.g. after
        // a client crash) before rejecting it as a second instance. To catch every dead connection it would have to
        // cover LobbyServerTimeOut + LobbyServerKeepAliveTimeout, but the client allows 30s in total for this request
        // plus connecting to the lobby, so keep it well below that.
        public TimeSpan ConcurrentLoginWaitPeriod = TimeSpan.FromSeconds(20);
        public string GameServerExecutable = "";
        public string GameServerExecutableArgs = "";
        public GameServerPickOrder GameServerPickOrder = GameServerPickOrder.RANDOM;
        public string SteamWebApiKey = "";
        public bool AutoRegisterNewUsers = true;
        public int MinPasswordLength = 8;
        public HashSet<LinkedAccount.AccountType> LinkedAccountAllowedTypes = new HashSet<LinkedAccount.AccountType>();
        public List<List<LinkedAccount.Condition>> LinkedAccountRegistrationConditions = new List<List<LinkedAccount.Condition>>();
        public List<List<LinkedAccount.Condition>> LinkedAccountLoginConditions = null;
        public HashSet<LinkedAccount.AccountType> LinkedAccountsForPasswordReset = new HashSet<LinkedAccount.AccountType>();
        public bool RequireRegistrationCode = false;
        public TimeSpan RegistrationCodeLifetime = TimeSpan.Zero;
        public TimeSpan TempPasswordLifetime = TimeSpan.FromHours(12);
        public bool DisableUserIpCheck = false;
        public int MaxLinkedAccounts = 6;
        public DBConfig Database = new DBConfig();
        public string UserApiKey = "";
        public int UserApiPort = 3002;
        public string AdminApiKey = "";
        public int AdminApiPort = 3001;
        public string ServiceApiKey = "";
        public int ServiceApiPort = 3003;
        public int ServiceTokenLifetimeDays = 365;
        public string TicketAuthKey = "";
        public string ClientIpHeader = "";
        public ushort MetricsPort = 1234;
        public bool AllowUsernamePasswordAuth = true;
        
        public bool PingOnGroupRequest = true;

        private static Lazy<EvosConfiguration> _instance = new Lazy<EvosConfiguration>(() =>
            new DeserializerBuilder().Build().Deserialize<EvosConfiguration>(File.ReadAllText("Config/settings.yaml")));

        private static EvosConfiguration Instance => _instance.Value;

        public static bool GetDevMode() => Instance.DevMode;

        public static int GetDirectoryServerPort() => Instance.DirectoryServerPort;

        public static string GetLobbyServerAddress() => Instance.LobbyServerAddress;

        public static int GetLobbyServerPort() => Instance.LobbyServerPort;

        public static TimeSpan GetLobbyServerTimeOut() => Instance.LobbyServerTimeOut;

        public static TimeSpan GetLobbyServerKeepAliveTimeout() => Instance.LobbyServerKeepAliveTimeout;

        public static TimeSpan GetConcurrentLoginWaitPeriod() => Instance.ConcurrentLoginWaitPeriod;

        /// <summary>
        /// Full path to server's "AtlasReactor.exe"
        /// </summary>
        /// <returns></returns>
        public static string GetGameServerExecutable() => Instance.GameServerExecutable;

        public static string GetGameServerExecutableArgs() => Instance.GameServerExecutableArgs;

        public static GameServerPickOrder GetGameServerPickOrder() => Instance.GameServerPickOrder;

        /// <summary>
        /// You can get one from https://steamcommunity.com/dev/registerkey
        /// </summary>
        /// <returns></returns>
        public static string GetSteamWebApiKey() => Instance.SteamWebApiKey;
        public static bool SteamApiEnabled => !string.IsNullOrWhiteSpace(GetSteamWebApiKey());

        public static bool GetAutoRegisterNewUsers() => Instance.AutoRegisterNewUsers;

        public static int GetMinPasswordLength() => Instance.MinPasswordLength;
        
        public static HashSet<LinkedAccount.AccountType> GetLinkedAccountAllowedTypes() => Instance.LinkedAccountAllowedTypes;
        
        public static List<List<LinkedAccount.Condition>> GetLinkedAccountRegistrationConditions() => Instance.LinkedAccountRegistrationConditions;
        
        public static List<List<LinkedAccount.Condition>> GetLinkedAccountLoginConditions() => Instance.LinkedAccountLoginConditions ?? GetLinkedAccountRegistrationConditions();
        
        public static HashSet<LinkedAccount.AccountType> GetLinkedAccountsForPasswordReset() => Instance.LinkedAccountsForPasswordReset;
        
        public static bool GetRequireRegistrationCode() => Instance.RequireRegistrationCode;
        
        public static TimeSpan GetRegistrationCodeLifetime() => Instance.RegistrationCodeLifetime;
        
        public static TimeSpan GetTempPasswordLifetime() => Instance.TempPasswordLifetime;
        
        public static bool GetDisableUserIpCheck() => Instance.DisableUserIpCheck;

        public static int GetMaxLinkedAccounts() => Instance.MaxLinkedAccounts;
        
        public static DBConfig GetDBConfig() => Instance.Database;

        public static bool GetPingOnGroupRequest() => Instance.PingOnGroupRequest;

        public static string GetAdminApiKey() => Instance.AdminApiKey;

        public static string GetUserApiKey() => Instance.UserApiKey;

        public static int GetAdminApiPort() => Instance.AdminApiPort;

        public static int GetUserApiPort() => Instance.UserApiPort;

        public static string GetServiceApiKey() => Instance.ServiceApiKey;

        public static int GetServiceApiPort() => Instance.ServiceApiPort;

        // The longest a service token may last, and how long one lasts unless the admin who creates it says otherwise
        public static int GetServiceTokenLifetimeDays() => Instance.ServiceTokenLifetimeDays;

        public static ushort GetMetricsPort() => Instance.MetricsPort;

        public static string GetClientIpHeader() => Instance.ClientIpHeader;

        public static string GetTicketAuthKey() => Instance.TicketAuthKey;

        public static bool GetAllowUsernamePasswordAuth() => Instance.AllowUsernamePasswordAuth;

        public static bool GetAllowTicketAuth() => !GetUserApiKey().IsNullOrEmpty() && !GetTicketAuthKey().IsNullOrEmpty();

        /// <summary>
        /// Validates dangerous configuration combinations at startup, failing fast before any server boots.
        /// DevMode grants unrestricted admin/dev access (auto-admin account, per-player admin commands,
        /// auto-approved game-server keys) and must never run against a persistent database.
        /// </summary>
        public static void ValidateConfiguration()
        {
            ValidateConfiguration(Instance.DevMode, Instance.Database.Type);
            ValidateApiKeyStrength(nameof(AdminApiKey), Instance.AdminApiKey);
            ValidateApiKeyStrength(nameof(UserApiKey), Instance.UserApiKey);
            ValidateApiKeyStrength(nameof(ServiceApiKey), Instance.ServiceApiKey);
            ValidateApiKeyStrength(nameof(TicketAuthKey), Instance.TicketAuthKey);
        }

        internal static void ValidateConfiguration(bool devMode, DBType dbType)
        {
            if (devMode && dbType != DBType.None)
            {
                throw new EvosException(
                    $"DevMode is enabled together with a persistent database (Database.Type: {dbType}). " +
                    "DevMode grants unrestricted admin/dev access and must never run against persistent data. " +
                    "Set DevMode: false, or use Database.Type: None for local development.");
            }
        }

        // Minimum length for a token-signing key. These keys sign HMAC-SHA512 JWTs, so a set key should carry
        // real entropy; 32 chars (256 bits) is the floor.
        internal const int MinApiKeyLength = 32;

        /// <summary>
        /// Rejects a token-signing key that is set but too weak. An empty key is a valid "feature disabled"
        /// value (the corresponding API server does not start / ticket auth stays off), so strength is only
        /// enforced when a key is actually configured.
        /// </summary>
        internal static void ValidateApiKeyStrength(string name, string key)
        {
            if (key.IsNullOrEmpty())
            {
                return;
            }

            if (key.Length < MinApiKeyLength)
            {
                throw new EvosException(
                    $"{name} is set but too weak ({key.Length} characters). Use a random secret of at least " +
                    $"{MinApiKeyLength} characters, or leave it empty to disable the corresponding feature.");
            }
        }

        public enum DBType
        {
            None,
            Mongo,
        }

        public class DBConfig
        {
            public DBType Type = DBType.None;
            public string URI = "localhost:27017";
            public string User = "user";
            public string Password = "password";
            public string Database = "atlas";
            public string Salt = "salt";
            public bool MongoDbSrv = false;
            public bool UseCredentials = true;
        }
    }
}
