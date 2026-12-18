import axios from "axios";

export interface LoginResponse {
    handle: string;
    token: string;
    banner: number;
}

export interface Status {
    players: PlayerData[];
    groups: GroupData[];
    queues: QueueData[];
    servers: ServerData[];
    games: GameData[];
}

export interface PlayerData {
    accountId: number;
    handle: string;
    bannerBg: number;
    bannerFg: number;
    status: string;
    titleId: number;
    factionData: PlayerFactionData;
    buildVersion: string;
}

export interface PlayerFactionData {
    factions: number[];
    selectedRibbonID: number;
}

export interface PlayerDetails {
    player: PlayerData;
    bannedUntil?: string;
    mutedUntil?: string;
    isVip: boolean;
    queueBlockedUntil?: string;
    queueDodgeCount?: number;
}

export interface GroupData {
    groupId: number;
    accountIds: number[];
}

export interface QueueData {
    type: string;
    subtype: string;
    groupIds: number[];
}

export interface ServerData {
    id: string;
    name: string;
}

// The lobby lists each custom game that has not started yet as a server with this name
const CUSTOM_GAME_SERVER_NAME = "Custom game";

export function isDedicatedServer(server: ServerData): boolean {
    return server.name !== CUSTOM_GAME_SERVER_NAME;
}

export interface GameData {
    id: string;
    ts: string;
    server: string;
    teamA: GamePlayerData[];
    teamB: GamePlayerData[];
    map: MapType;
    status: string;
    turn: number;
    teamAScore: number;
    teamBScore: number;
    gameType: string;
    gameSubType: string;
}

export interface GamePlayerData {
    accountId: number;
    characterType: CharacterType;
}

export interface PenaltyInfo {
    accountId: number;
    durationMinutes: number;
    description: string
}

export interface RegistrationCodeRequest {
    issueFor: string;
}

export interface RegistrationCodeResponse {
    code: string;
}

export interface RegistrationCodeEntry {
    code: string;
    issuedBy: number;
    issuedByHandle: string;
    issuedTo: number;
    issuedToHandle: string;
    issuedAt: string;
    expiresAt: string;
    usedAt: string;
    discordUserId: string | null;
    discordUserName: string | null;
    discordDisplayName: string | null;
    discordAvatarUrl: string | null;
}

export interface RegistrationCodesResponse {
    entries: RegistrationCodeEntry[];
}

export interface UsernameRequestEntry {
    requestedUsername: string;
    discordUserId: string;
    discordUserName: string;
    discordDisplayName: string;
    discordAvatarUrl: string;
    discordCreatedAt: string;
    discordJoinedAt: string | null;
    requestedAt: string;
}

export interface UsernameRequestsResponse {
    entries: UsernameRequestEntry[];
}

export interface SearchResults {
    players: PlayerData[];
}

export interface AdminMessage {
    from: number;
    fromHandle: string;
    text: string;
    sentAt: string;
    viewedAt: string;
}

export interface AdminMessagesResponse {
    entries: AdminMessage[];
}

export enum CharacterType {
    None = 'None',
    BattleMonk = 'BattleMonk',
    BazookaGirl = 'BazookaGirl',
    DigitalSorceress = 'DigitalSorceress',
    Gremlins = 'Gremlins',
    NanoSmith = 'NanoSmith',
    RageBeast = 'RageBeast',
    RobotAnimal = 'RobotAnimal',
    Scoundrel = 'Scoundrel',
    Sniper = 'Sniper',
    SpaceMarine = 'SpaceMarine',
    Spark = 'Spark',
    TeleportingNinja = 'TeleportingNinja',
    Thief = 'Thief',
    Tracker = 'Tracker',
    Trickster = 'Trickster',
    PunchingDummy = 'PunchingDummy',
    Rampart = 'Rampart',
    Claymore = 'Claymore',
    Blaster = 'Blaster',
    FishMan = 'FishMan',
    Exo = 'Exo',
    Soldier = 'Soldier',
    Martyr = 'Martyr',
    Sensei = 'Sensei',
    PendingWillFill = 'PendingWillFill',
    Manta = 'Manta',
    Valkyrie = 'Valkyrie',
    Archer = 'Archer',
    TestFreelancer1 = 'TestFreelancer1',
    TestFreelancer2 = 'TestFreelancer2',
    Samurai = 'Samurai',
    Gryd = 'Gryd',
    Cleric = 'Cleric',
    Neko = 'Neko',
    Scamp = 'Scamp',
    FemaleWillFill = 'FemaleWillFill',
    Dino = 'Dino',
    Iceborg = 'Iceborg',
    Fireborg = 'Fireborg',
    Last = 'Last',
}

export enum MapType {
    CargoShip_Deathmatch = 'CargoShip_Deathmatch',
    Casino01_Deathmatch = 'Casino01_Deathmatch',
    EvosLab_Deathmatch = 'EvosLab_Deathmatch',
    Oblivion_Deathmatch = 'Oblivion_Deathmatch',
    Reactor_Deathmatch = 'Reactor_Deathmatch',
    RobotFactory_Deathmatch = 'RobotFactory_Deathmatch',
    Skyway_Deathmatch = 'Skyway_Deathmatch',
}

export enum PendingShutdownType {
    None = 'None',
    Now = 'Now',
    WaitForGamesToEnd = 'WaitForGamesToEnd',
    WaitForPlayersToLeave = 'WaitForPlayersToLeave',
}

export interface ServerMessageData {
    msg: any;
    severity: EvosServerMessageSeverity;
}

export enum Language {
    en = 'en',
    fr = 'fr',
    de = 'de',
    ru = 'ru',
    es = 'es',
    it = 'it',
    pl = 'pl',
    pt = 'pt',
    ko = 'ko',
    zh = 'zh',
    nl = 'nl',
    br = 'br',
}

export enum EvosServerMessageType {
    MessageOfTheDay = 'MessageOfTheDay',
    MessageOfTheDayPopup = 'MessageOfTheDayPopup',
    LauncherMessageOfTheDay = 'LauncherMessageOfTheDay',
    LauncherNotification = 'LauncherNotification',
}

export enum EvosServerMessageSeverity {
    Warning = 'Warning',
    Success = 'Success',
    Error = 'Error',
    Info = 'Info',
}

export const MessagesWithMetadata = new Set([
    EvosServerMessageType.LauncherMessageOfTheDay,
    EvosServerMessageType.LauncherNotification
]);

export function asDate(date?: string): Date | undefined {
    return date ? new Date(date) : undefined;
}

export function formatDate(ts: string): string {
    return ts ? new Date(ts).toLocaleString() : "N/A";
}

export function formatRelativeTime(ts: string): string {
    if (!ts) {
        return "";
    }
    const seconds = Math.max(0, (new Date().getTime() - new Date(ts).getTime()) / 1000);
    const units: [number, string][] = [
        [60, "second"],
        [60, "minute"],
        [24, "hour"],
        [7, "day"],
        [4.34524, "week"],
        [12, "month"],
        [Number.POSITIVE_INFINITY, "year"],
    ];
    let value = seconds;
    let unit = "second";
    for (const [size, name] of units) {
        unit = name;
        if (value < size) {
            break;
        }
        value /= size;
    }
    const rounded = Math.floor(value);
    return `${rounded} ${unit}${rounded === 1 ? "" : "s"} ago`;
}

export function cap(txt: string): string {
    return txt.charAt(0).toUpperCase() + txt.slice(1);
}

export function toMap<I, K, V>(input: I[], keyMapper: (i: I) => K, valueMapper: (i: I) => V): Map<K, V> {
    const res = new Map<K, V>();
    input.forEach(i => res.set(keyMapper(i), valueMapper(i)));
    return res;
}

export function makeServerMsgData(msgMap: Map<Language, string>, severity: EvosServerMessageSeverity): ServerMessageData {
    return {
        msg: Object.fromEntries(msgMap),
        severity: severity,
    }
}

const baseUrl = ""

export function login(abort: AbortController, username: string, password: string) {
    return axios.post<LoginResponse>(
        baseUrl + "/api/admin/login",
        { UserName: username, Password: password },
        { signal: abort.signal });
}

export function getStatus(authHeader: string) {
    return axios.get<Status>(
        baseUrl + "/api/admin/lobby/status",
        { headers: { 'Authorization': authHeader } });
}

export function findPlayers(abort: AbortController, authHeader: string, query: string) {
    return axios.get<SearchResults>(
        baseUrl + "/api/admin/player/find",
        { params: { query: query }, headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getPlayer(abort: AbortController, authHeader: string, accountId: number) {
    return axios.get<PlayerDetails>(
        baseUrl + "/api/admin/player/details",
        { params: { AccountId: accountId }, headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getPlayers(abort: AbortController, authHeader: string, accountIds: number[]) {
    return axios.post<SearchResults>(
        baseUrl + "/api/admin/player/details",
        { accountIds: accountIds },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function pauseQueue(abort: AbortController, authHeader: string, paused: boolean) {
    return axios.put(
        baseUrl + "/api/admin/queue/paused",
        { Paused: paused },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function scheduleShutdown(abort: AbortController, authHeader: string, type: PendingShutdownType) {
    return axios.put(
        baseUrl + "/api/admin/server/shutdown",
        { Type: type },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function broadcast(abort: AbortController, authHeader: string, message: string, popup: boolean) {
    return axios.post(
        baseUrl + "/api/admin/lobby/broadcast",
        { Msg: message, Popup: popup },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function mute(authHeader: string, penaltyInfo: PenaltyInfo) {
    return axios.post(
        baseUrl + "/api/admin/player/muted",
        penaltyInfo,
        { headers: { 'Authorization': authHeader } });
}

export function ban(authHeader: string, penaltyInfo: PenaltyInfo) {
    return axios.post(
        baseUrl + "/api/admin/player/banned",
        penaltyInfo,
        { headers: { 'Authorization': authHeader } });
}

export function setVip(abort: AbortController, authHeader: string, accountId: number, isVip: boolean) {
    return axios.post(
        baseUrl + "/api/admin/player/vip",
        { accountId, isVip },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function clearQueuePenalty(abort: AbortController, authHeader: string, accountId: number) {
    return axios.post(
        baseUrl + "/api/admin/player/queuePenalty/clear",
        { accountId },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function sendWhisper(abort: AbortController, authHeader: string, accountId: number, sender: string, message: string, popup: boolean) {
    return axios.post(
        baseUrl + "/api/admin/player/whisper",
        { accountId, sender, message, popup },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function sendAdminMessage(abort: AbortController, authHeader: string, accountId: number, msg: string) {
    return axios.post(
        baseUrl + "/api/admin/player/adminMessage",
        { accountId: accountId, description: msg },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getAdminMessages(abort: AbortController, authHeader: string, accountId: number) {
    return axios.get<AdminMessagesResponse>(
        baseUrl + "/api/admin/player/adminMessage",
        { params: { accountId: accountId }, headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function issueRegistrationCode(abort: AbortController, authHeader: string, data: RegistrationCodeRequest) {
    return axios.post<RegistrationCodeResponse>(
        baseUrl + "/api/admin/player/registrationCode",
        data,
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getRegistrationCodes(abort: AbortController, authHeader: string, before: Date) {
    return axios.get<RegistrationCodesResponse>(
        baseUrl + "/api/admin/player/registrationCode",
        { params: { before: Math.floor(before.getTime() / 1000) }, headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getUsernameRequests(abort: AbortController, authHeader: string) {
    return axios.get<UsernameRequestsResponse>(
        baseUrl + "/api/admin/player/usernameRequests",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function confirmUsernameRequest(abort: AbortController, authHeader: string, discordUserId: string, requestedUsername: string) {
    return axios.post(
        baseUrl + "/api/admin/player/usernameRequest/confirm",
        { discordUserId, requestedUsername },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function declineUsernameRequest(abort: AbortController, authHeader: string, discordUserId: string, requestedUsername: string, reason: string) {
    return axios.post(
        baseUrl + "/api/admin/player/usernameRequest/decline",
        { discordUserId, requestedUsername, reason },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function generateTempPassword(abort: AbortController, authHeader: string, accountId: number) {
    return axios.post<RegistrationCodeResponse>(
        baseUrl + "/api/admin/player/generateTempPassword",
        { accountId: accountId },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getMotd(abort: AbortController, type: EvosServerMessageType) {
    return axios.get<ServerMessageData>(
        baseUrl + "/api/admin/lobby/motd/" + type,
        { signal: abort.signal });
}

export function setMotd(abort: AbortController, authHeader: string, type: EvosServerMessageType, msg: ServerMessageData) {
    return axios.put(
        baseUrl + "/api/admin/lobby/motd/" + type,
        msg,
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function shutdownServer(abort: AbortController, authHeader: string, processCode: string) {
    return axios.post(
        baseUrl + "/api/admin/server/shutdowngame",
        { processCode: processCode},
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function reloadProxyConfig(abort: AbortController, authHeader: string) {
    return axios.post(
        baseUrl + "/api/admin/proxy/reload",
        {},
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export interface ChatMessage {
    message: string;
    senderId: number;
    senderHandle: string;
    game: string;
    time: string;
    character: CharacterType;
    team: Team;
    isMuted: boolean;
    recipients: number[];
    blockedRecipients: number[];
    type: ChatType;
}

export interface ChatHistoryResponse {
    messages: ChatMessage[];
}

export enum Team {
    Invalid = 'Invalid',
    TeamA = 'TeamA',
    TeamB = 'TeamB',
    Objects = 'Objects',
    Spectator = 'Spectator'
}

export enum ChatType {
    GlobalChat = 'GlobalChat',
    GameChat = 'GameChat',
    TeamChat = 'TeamChat',
    GroupChat = 'GroupChat',
    WhisperChat = 'WhisperChat',
    CombatLog = 'CombatLog',
    SystemMessage = 'SystemMessage',
    Error = 'Error',
    Exception = 'Exception',
    BroadcastMessage = 'BroadcastMessage',
    PingChat = 'PingChat',
    ScriptedChat = 'ScriptedChat',
    NUM_VALUES = 'NUM_VALUES'
}

export const chatTypeColors = new Map<ChatType, string>([
    [ChatType.GlobalChat, 'rgba(80,80,80,0)'],
    [ChatType.GameChat, '#655a01'],
    [ChatType.TeamChat, '#004f6a'],
    [ChatType.GroupChat, '#146700'],
    [ChatType.WhisperChat, '#5a015a'],
    [ChatType.CombatLog, '#006053'],
    [ChatType.SystemMessage, '#006053'],
    [ChatType.Error, '#006053'],
    [ChatType.Exception, '#006053'],
    [ChatType.BroadcastMessage, '#006053'],
    [ChatType.PingChat, '#006053'],
    [ChatType.ScriptedChat, '#006053'],
]);

export interface UserFeedback {
    accountId: number;
    time: string;
    context: string;
    message: string;
    reason: FeedbackReason;
    reportedPlayerAccountId: number;
    reportedPlayerHandle: string;
}

export interface UserFeedbackResponse {
    feedback: UserFeedback[];
}

export enum FeedbackReason {
    None = 'None',
    Suggestion = 'Suggestion',
    Bug = 'Bug',
    UnsportsmanlikeConduct = 'UnsportsmanlikeConduct',
    VerbalHarassment = 'VerbalHarassment',
    LeavingTheGameAFK = 'LeavingTheGameAFK',
    HateSpeech = 'HateSpeech',
    IntentionallyFeeding = 'IntentionallyFeeding',
    SpammingAdvertising = 'SpammingAdvertising',
    OffensiveName = 'OffensiveName',
    Other = 'Other',
    Botting = 'Botting'
}

export function getChatHistory(
    abort: AbortController, 
    authHeader: string, 
    accountId: number, 
    date: number,
    before: boolean,
    includeBlocked?: boolean,
    includeGeneral?: boolean,
    limit?: number
) {
    return axios.get<ChatHistoryResponse>(
        baseUrl + "/api/admin/moderation/chatHistory",
        { 
            params: { 
                accountId: accountId,
                after: before ? undefined : date,
                before: before ? date : undefined,
                includeBlocked: includeBlocked,
                includeGeneral: includeGeneral,
                limit: limit
            }, 
            headers: { 'Authorization': authHeader }, 
            signal: abort.signal 
        }
    );
}

export function getSentFeedback(
    abort: AbortController,
    authHeader: string,
    accountId: number
) {
    return axios.get<UserFeedbackResponse>(
        baseUrl + "/api/admin/moderation/sentFeedback",
        {
            params: { accountId: accountId },
            headers: { 'Authorization': authHeader },
            signal: abort.signal
        }
    );
}

export function getReceivedFeedback(
    abort: AbortController,
    authHeader: string,
    accountId: number
) {
    return axios.get<UserFeedbackResponse>(
        baseUrl + "/api/admin/moderation/receivedFeedback",
        {
            params: { accountId: accountId },
            headers: { 'Authorization': authHeader },
            signal: abort.signal
        }
    );
}

export enum PlayerGameResult {
    NoResult = 'NoResult',
    Tie = 'Tie',
    Win = 'Win',
    Lose = 'Lose'
}

export const resultColors = new Map<PlayerGameResult, string>([
    [PlayerGameResult.NoResult, 'rgba(0,0,0,0)'],
    [PlayerGameResult.Tie, 'rgba(255,255,0,0.16)'],
    [PlayerGameResult.Win, 'rgba(0,255,0,0.1)'],
    [PlayerGameResult.Lose, 'rgba(255,0,0,0.1)'],
]);

export interface MatchActor {
    character: CharacterType;
    team: Team;
    isPlayer: boolean;
}

export interface MatchComponent {
    matchTime: string;
    result: PlayerGameResult;
    kills: number;
    characterUsed: CharacterType;
    gameType: string;
    mapName: string;
    turnsPlayed: number;
    gameMode: string;
    participants: MatchActor[];
}

export interface MatchDetails {
    deaths: number;
    takedowns: number;
    damageDealt: number;
    damageTaken: number;
    healing: number;
    contribution: number;
    matchResults: MatchResultsStats;
    groupSize: number;
    tier: string;
    points: number;
}

export interface TeamStatline {
    player: PlayerIdentity;
    character: CharacterInfo;
    combatStats: CombatStats;
    performance: PerformanceStats;
    customization: PlayerCustomization;
    abilityMods: number[];
    unusedCatalysts: CatalystPhaseInfo;
}

export interface PlayerIdentity {
    playerId: number;
    accountId: number;
    displayName: string;
    isPerspectivePlayer: boolean;
    isAlly: boolean;
    playerType: string;
}

export interface CharacterInfo {
    type: CharacterType;
}

export interface CombatStats {
    kills: number;
    deaths: number;
    damageDealt: number;
    damageTaken: number;
    healing: number;
    assists: number;
    absorbedDamage: number;
}

export interface PerformanceStats {
    turnsPlayed: number;
    averageLockInTime: number;
    contributionScore: number;
}

export interface PlayerCustomization {
    titleId: number;
    titleLevel: number;
    bannerId: number;
    emblemId: number;
    ribbonId: number;
}

export interface CatalystPhaseInfo {
    hasPrepPhase: boolean;
    hasDashPhase: boolean;
    hasBlastPhase: boolean;
}

export interface Score {
    teamAScore: number;
    teamBScore: number;
}

export interface MatchResultsStats {
    friendlyTeamStats: TeamStatline[];
    enemyTeamStats: TeamStatline[];
    score: Score;
    victoryCondition: string;
    victoryConditionTurns: number;
    gameDuration: number;
}

export interface MatchFreelancerStats {
    characterType: CharacterType;
    totalAssists: number;
    totalDeaths: number;
    totalBadgePoints: number;
    energyGainPerTurn: number;
    damagePerTurn: number;
    damageEfficiency: number;
    killParticipation: number;
    supportPerTurn: number;
    damageTakenPerTurn: number;
    damageDonePerLife: number;
    mmr: number;
    teamMitigation: number;
    totalTurns: number;
}

export interface MatchData {
    createDate: string;
    updateDate: string;
    gameServerProcessCode: string;
    matchComponent: MatchComponent;
    matchDetailsComponent: MatchDetails;
    matchFreelancerStats: MatchFreelancerStats;
}

export function getMatch(abort: AbortController, authHeader: string, accountId: number, matchId: string) {
    return axios.get<MatchData>(
        baseUrl + "/api/admin/match",
        {
            params: {
                accountId: accountId,
                matchId: matchId
            },
            headers: { 'Authorization': authHeader },
            signal: abort.signal
        }
    );
}

export interface MatchHistoryEntry {
    matchId: string;
    createDate: string;
    matchTime: string;
    character: CharacterType;
    gameType: string;
    subType: string;
    mapName: string;
    numOfTurns: number;
    teamAScore: number;
    teamBScore: number;
    team: Team;
    result: PlayerGameResult;
}

export interface MatchHistoryResponse {
    matches: MatchHistoryEntry[];
}

export function getMatchHistory(
    abort: AbortController,
    authHeader: string,
    accountId: number,
    date: number,
    before: boolean,
    limit?: number
) {
    return axios.get<MatchHistoryResponse>(
        baseUrl + "/api/admin/player/matches",
        {
            params: {
                accountId: accountId,
                after: before ? undefined : date,
                before: before ? date : undefined,
                limit: limit
            },
            headers: { 'Authorization': authHeader },
            signal: abort.signal
        }
    );
}

export interface GameServerKey {
    fingerprint: string;
    status: string;
    firstSeenAt: string;
    approvedAt?: string;
    approvedByHandle?: string;
    lastConnectedAt?: string;
    lastConnectionAddress?: string;
    lastActualAddress?: string;
    approvedActualAddress?: string;
    lastBuildVersion?: string;
    lastName?: string;
}

export interface GameServerKeysResponse {
    keys: GameServerKey[];
}

export function getGameServerKeys(abort: AbortController, authHeader: string) {
    return axios.get<GameServerKeysResponse>(
        baseUrl + "/api/admin/gameServer/keys",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function setGameServerKeyStatus(abort: AbortController, authHeader: string, fingerprint: string, approve: boolean) {
    return axios.post(
        baseUrl + "/api/admin/gameServer/keys/" + fingerprint,
        { approve },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Must match DisableFlags in LobbyServer2/LobbyServer/GameMode/GameTypeAvailabilityManager.cs
export enum DisableFlags {
    None = 0,
    Games = 1, // being in the queue, readying up outside a game, creating or joining any game
    GroupManagement = 2, // inviting, joining, leaving, kicking, promoting
}

export interface GameTypeBlock {
    source: string;
    reason: string;
    flags: number;
}

export interface GameTypeBlocksResponse {
    blocks: GameTypeBlock[];
}

export function getGameTypeBlocks(abort: AbortController, authHeader: string, accountId: number) {
    return axios.get<GameTypeBlocksResponse>(
        baseUrl + "/api/admin/player/gameTypeBlocks",
        { params: { accountId }, headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Refused (409) if the player already has a block from the source
export function addGameTypeBlock(abort: AbortController, authHeader: string, accountId: number, block: GameTypeBlock) {
    return axios.post(
        baseUrl + "/api/admin/player/gameTypeBlocks",
        { accountId, ...block },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Refused (404) if the player no longer has a block from the source
export function editGameTypeBlock(abort: AbortController, authHeader: string, accountId: number, block: GameTypeBlock) {
    return axios.put(
        baseUrl + "/api/admin/player/gameTypeBlocks",
        { accountId, ...block },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Refused (404) if the player no longer has a block from the source
export function liftGameTypeBlock(abort: AbortController, authHeader: string, accountId: number, source: string) {
    return axios.delete(
        baseUrl + "/api/admin/player/gameTypeBlocks",
        { data: { accountId, source }, headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Match events (MatchEventController). Every action answers with the event as it is after it. A refusal is 400 for a
// wrong request, 404 for no such event and 409 for "not now", with the reason in `message` and its kind in `error`.
// An admin sees and runs every event, the ones services created on the service API included (`owner`).

export enum MatchEventState {
    Pending = 'Pending', // created; its players are not held to anything yet
    Active = 'Active', // its players are blocked from games and group changes and grouped by team
    InProgress = 'InProgress', // as Active, while a match is played
    Completed = 'Completed',
    Cancelled = 'Cancelled',
}

export enum EventMatchOutcome {
    InProgress = 'InProgress',
    TeamAWon = 'TeamAWon',
    TeamBWon = 'TeamBWon',
    Tie = 'Tie',
    NoResult = 'NoResult', // the game server was lost, or the game was ended with no result
    Cancelled = 'Cancelled', // called off before launch: a dodge, a player who left, a lost game server
}

export interface EventPlayer {
    accountId: number;
    handle: string;
    // Their own character, then the ones they control besides it; empty for the one they have selected
    characters: CharacterType[];
    // The one they play: the event's, or an asymmetric one if they control several characters
    subType: string;
}

export interface EventMatch {
    processCode?: string;
    map?: string;
    startedAt: string;
    endedAt?: string;
    outcome: EventMatchOutcome;
    gameStatus?: string; // while the match is played
    turns: number;
    teamAPoints: number;
    teamBPoints: number;
}

// The service token something was created with on the service API: an event, a prompt or a map pick/ban session
export interface ServiceTokenOwner {
    id: string;
    name: string;
}

export interface MatchEvent {
    id: string;
    name: string;
    state: MatchEventState;
    subType: string;
    teamA: EventPlayer[];
    teamB: EventPlayer[];
    createdAt: string;
    owner?: ServiceTokenOwner; // the service token it was created with; none for an admin's
    finishedAt?: string;
    matches: EventMatch[];
}

export interface MatchEventsResponse {
    events: MatchEvent[];
}

// A map as the API answers it: its name in the game, which requests give, and the name players see
export interface GameMap {
    name: string;
    displayName: string;
}

export interface EventSubType {
    name: string;
    // How many characters a team's players control in all: one each, or as many as they are given
    teamACharacters: number;
    teamBCharacters: number;
    // How many characters a player can be given; none counts as one, the one they have selected
    charactersPerPlayer: number[];
    maps: GameMap[];
}

export interface EventSubTypesResponse {
    subTypes: EventSubType[];
}

export interface EventPlayerRequest {
    accountId: number;
    characters: CharacterType[];
}

export interface CreateEventRequest {
    name: string;
    subType: string;
    teamA: EventPlayerRequest[];
    teamB: EventPlayerRequest[];
}

// Every event, the finished ones for a day
export function getEvents(abort: AbortController, authHeader: string) {
    return axios.get<MatchEventsResponse>(
        baseUrl + "/api/admin/event",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// The sub types an event can be played as
export function getEventSubTypes(abort: AbortController, authHeader: string) {
    return axios.get<EventSubTypesResponse>(
        baseUrl + "/api/admin/event/subTypes",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function createEvent(abort: AbortController, authHeader: string, request: CreateEventRequest) {
    return axios.post<MatchEvent>(
        baseUrl + "/api/admin/event",
        request,
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

function eventAction(abort: AbortController, authHeader: string, id: string, action: string, body?: object) {
    return axios.post<MatchEvent>(
        baseUrl + `/api/admin/event/${id}/${action}`,
        body ?? {},
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Blocks the players, selects the characters the event gives them, and groups each team
export function activateEvent(abort: AbortController, authHeader: string, id: string) {
    return eventAction(abort, authHeader, id, "activate");
}

// Answers once the game has taken the players in; map: one of the sub type's, or none for one from its pool
export function startEventMatch(abort: AbortController, authHeader: string, id: string, map?: string) {
    return eventAction(abort, authHeader, id, "start", { map });
}

// Refused while a match is played
export function completeEvent(abort: AbortController, authHeader: string, id: string) {
    return eventAction(abort, authHeader, id, "complete");
}

// Ends a match being played with no result
export function cancelEvent(abort: AbortController, authHeader: string, id: string) {
    return eventAction(abort, authHeader, id, "cancel");
}

// Service tokens (ServiceTokenController): what external software uses on the service API. A refusal is 400 for a
// wrong request, 404 for no such token and 409 for one revoked already, with the reason in `message` and its kind in
// `error`.

export enum ServiceTokenStatus {
    Active = 'Active',
    Expired = 'Expired',
    Revoked = 'Revoked',
}

export interface ServiceToken {
    id: string;
    name: string;
    description?: string;
    // ServiceScope names: each opens the routes of one feature of the service API
    scopes: string[];
    // Whether it can renew itself: a new JWT, valid for its lifetime from then on
    renewable: boolean;
    lifetimeDays: number;
    // Where the lobby sends its webhooks; none if it has no webhook
    webhookUrl?: string;
    createdAt: string;
    createdByAccountId: number;
    createdByHandle?: string;
    renewedAt?: string;
    expiresAt: string;
    revokedAt?: string;
    revokedByAccountId?: number;
    revokedByHandle?: string;
    status: ServiceTokenStatus;
}

export interface ServiceTokensResponse {
    tokens: ServiceToken[];
    // What a new token may have: every scope there is, and the longest lifetime
    scopes: string[];
    maxLifetimeDays: number;
}

export interface CreateServiceTokenRequest {
    name: string;
    description?: string;
    scopes: string[];
    renewable: boolean;
    // None for the longest allowed
    lifetimeDays?: number;
    // None for no webhook
    webhookUrl?: string;
}

export interface CreatedServiceToken {
    token: ServiceToken;
    // Shown this once: the lobby keeps only the token's secret
    jwt: string;
    // The key its webhooks are signed with, which the receiver needs, if it has a webhook; shown this once too
    webhookSecret?: string;
}

export interface ServiceTokenWebhookSet {
    token: ServiceToken;
    // The token's new webhook secret, shown this once; none if the webhook was cleared
    webhookSecret?: string;
}

// Every token, newest first, the expired and revoked ones included
export function getServiceTokens(abort: AbortController, authHeader: string) {
    return axios.get<ServiceTokensResponse>(
        baseUrl + "/api/admin/service/token",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function createServiceToken(abort: AbortController, authHeader: string, request: CreateServiceTokenRequest) {
    return axios.post<CreatedServiceToken>(
        baseUrl + "/api/admin/service/token",
        request,
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Requests made with it are refused at once
export function revokeServiceToken(abort: AbortController, authHeader: string, id: string) {
    return axios.post<ServiceToken>(
        baseUrl + `/api/admin/service/token/${id}/revoke`,
        {},
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Sets where the token's webhooks go, with a new webhook secret, even if the URL is the same; none clears the webhook
export function setServiceTokenWebhook(
    abort: AbortController,
    authHeader: string,
    id: string,
    webhookUrl: string | undefined) {
    return axios.put<ServiceTokenWebhookSet>(
        baseUrl + `/api/admin/service/token/${id}/webhook`,
        { webhookUrl },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Confirmation prompts (ConfirmationPromptController): yes/no questions the Confirm chat bot whispers to a player. A
// refusal is 400 for a wrong request or an unknown player, 404 for no such prompt and 409 for one finished already,
// with the reason in `message` and its kind in `error`. An admin sees and cancels every prompt, the ones services
// created on the service API included (`owner`).

export enum ConfirmationPromptState {
    Pending = 'Pending',
    Confirmed = 'Confirmed',
    Declined = 'Declined',
    Cancelled = 'Cancelled',
    Expired = 'Expired',
}

export interface ConfirmationPrompt {
    id: string;
    accountId: number;
    handle?: string;
    text: string;
    state: ConfirmationPromptState;
    createdAt: string;
    createdByAccountId?: number; // the admin who created it; none for a service's
    createdByHandle?: string;
    owner?: ServiceTokenOwner; // the service token it was created with; none for an admin's
    expiresAt: string;
    finishedAt?: string;
}

export interface ConfirmationPromptsResponse {
    prompts: ConfirmationPrompt[];
}

export interface ConfirmationPromptSettings {
    maxTextLength: number;
    defaultLifetimeMinutes: number;
    minLifetimeMinutes: number;
    maxLifetimeMinutes: number;
}

export interface CreateConfirmationPromptRequest {
    accountId: number;
    text: string;
    lifetimeMinutes?: number;
}

// The pending prompts and the ones finished in the last day, newest first
export function getConfirmationPrompts(abort: AbortController, authHeader: string) {
    return axios.get<ConfirmationPromptsResponse>(
        baseUrl + "/api/admin/prompt",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getConfirmationPromptSettings(abort: AbortController, authHeader: string) {
    return axios.get<ConfirmationPromptSettings>(
        baseUrl + "/api/admin/prompt/settings",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Whispered to the player at once if they are online and have no other prompt to answer
export function createConfirmationPrompt(
    abort: AbortController,
    authHeader: string,
    request: CreateConfirmationPromptRequest) {
    return axios.post<ConfirmationPrompt>(
        baseUrl + "/api/admin/prompt",
        request,
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// The player is told if it is the one they are shown
export function cancelConfirmationPrompt(abort: AbortController, authHeader: string, id: string) {
    return axios.post<ConfirmationPrompt>(
        baseUrl + `/api/admin/prompt/${id}/cancel`,
        {},
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Map pick/ban sessions (MapPickBanController): two captains take turns whispering the Maps chat bot to ban and pick
// maps from a pool until the maps of their match are set. A turn not taken in time is taken at random. Every action
// answers with the session as it is after it. A refusal is 400 for a wrong request or an unknown player, 404 for no
// such session and 409 for an offline or busy captain or a finished session, with the reason in `message` and its kind
// in `error`. An admin sees and aborts every session, the ones services started on the service API included (`owner`).

export enum MapPickBanState {
    InProgress = 'InProgress',
    Completed = 'Completed',
    Aborted = 'Aborted',
}

export enum MapPickBanAction {
    Ban = 'Ban',
    Pick = 'Pick',
}

export interface MapPickBanChoice {
    action: MapPickBanAction;
    captainAccountId: number;
    map: GameMap;
    random: boolean; // made for the captain once their time was up
    at: string;
}

export interface MapPickBanSession {
    id: string;
    captainAAccountId: number; // bans first
    captainAHandle?: string;
    captainBAccountId: number;
    captainBHandle?: string;
    pickCount: number;
    pool: GameMap[];
    stepTimeSeconds: number;
    startedByAccountId?: number;
    startedByHandle?: string;
    owner?: ServiceTokenOwner;
    startedAt: string;
    state: MapPickBanState;
    choices: MapPickBanChoice[]; // the bans and picks so far, in order
    totalSteps: number;
    // Whose turn it is, to do what, and when it is taken at random; none once finished
    currentCaptainAccountId?: number;
    currentAction?: MapPickBanAction;
    stepDeadline?: string;
    result: GameMap[]; // the maps of the match, in order, once completed: the picks, then the map left
    finishedAt?: string;
}

export interface MapPickBanSessionsResponse {
    sessions: MapPickBanSession[];
}

// What a new session may have, and has unless the request says otherwise
export interface MapPickBanSettings {
    pickCounts: number[];
    poolSize: number;
    defaultPool: string[];
    maps: GameMap[]; // the maps a pool may have
    defaultStepTimeSeconds: number;
    minStepTimeSeconds: number;
    maxStepTimeSeconds: number;
}

export interface StartMapPickBanRequest {
    captainAAccountId: number;
    captainBAccountId: number;
    pickCount: number;
    maps?: string[]; // the pool's map names; the default pool if none
    stepTimeSeconds?: number;
}

// The sessions in progress and the ones finished in the last day, newest first
export function getMapPickBanSessions(abort: AbortController, authHeader: string) {
    return axios.get<MapPickBanSessionsResponse>(
        baseUrl + "/api/admin/mapPickBan",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function getMapPickBanSettings(abort: AbortController, authHeader: string) {
    return axios.get<MapPickBanSettings>(
        baseUrl + "/api/admin/mapPickBan/settings",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Both captains must be online and in no other session. The bot announces it to both captains' groups and asks
// captain A for the first ban.
export function startMapPickBan(abort: AbortController, authHeader: string, request: StartMapPickBanRequest) {
    return axios.post<MapPickBanSession>(
        baseUrl + "/api/admin/mapPickBan",
        request,
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// The bot tells both captains' groups
export function abortMapPickBan(abort: AbortController, authHeader: string, id: string) {
    return axios.post<MapPickBanSession>(
        baseUrl + `/api/admin/mapPickBan/${id}/abort`,
        {},
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// The tournament (TournamentController): the one the Tournament chat bot takes players' commands for, one at a time. A
// service creates it on the service API and runs it: the bot sends the service each command. An admin may create one
// to try the bot out: the lobby takes its commands itself. Every action answers with the tournament. A refusal is 400
// for a wrong name, 404 for no such tournament and 409 while another exists, with the reason in `message` and its kind
// in `error`.

// TournamentManager.MaxNameLength
export const TOURNAMENT_MAX_NAME_LENGTH = 100;

export interface Tournament {
    id: string;
    name: string;
    createdAt: string;
    createdByAccountId?: number; // the admin who created it; none for a service's
    createdByHandle?: string;
    owner?: ServiceTokenOwner; // the service token that created it and runs it; none for an admin's
}

export interface TournamentsResponse {
    tournaments: Tournament[]; // the tournament, if there is one
}

export function getTournaments(abort: AbortController, authHeader: string) {
    return axios.get<TournamentsResponse>(
        baseUrl + "/api/admin/tournament",
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// An admin's, to try the bot out
export function createTournament(abort: AbortController, authHeader: string, name: string) {
    return axios.post<Tournament>(
        baseUrl + "/api/admin/tournament",
        { name },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

export function renameTournament(abort: AbortController, authHeader: string, id: string, name: string) {
    return axios.put<Tournament>(
        baseUrl + `/api/admin/tournament/${id}`,
        { name },
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}

// Deletes it: answers with it as it was
export function endTournament(abort: AbortController, authHeader: string, id: string) {
    return axios.post<Tournament>(
        baseUrl + `/api/admin/tournament/${id}/end`,
        {},
        { headers: { 'Authorization': authHeader }, signal: abort.signal });
}