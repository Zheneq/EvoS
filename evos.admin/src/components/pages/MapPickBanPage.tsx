import React, {useCallback, useEffect, useMemo, useState} from 'react';
import {
    Alert,
    Box,
    Button,
    Card,
    Chip,
    Link,
    Stack,
    Table,
    TableBody,
    TableCell,
    TableContainer,
    TableHead,
    TableRow,
    TextField,
    ToggleButton,
    ToggleButtonGroup,
    Tooltip,
    Typography,
} from '@mui/material';
import {Link as RouterLink, useNavigate} from 'react-router-dom';
import {useAuthHeader} from 'react-auth-kit';
import MapRoundedIcon from '@mui/icons-material/MapRounded';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import {
    abortMapPickBan,
    formatDate,
    formatRelativeTime,
    getMapPickBanSessions,
    getMapPickBanSettings,
    getStatus,
    MapPickBanAction,
    MapPickBanSession,
    MapPickBanSettings,
    MapPickBanState,
    PlayerData,
    startMapPickBan,
} from '../../lib/Evos';
import {EvosError, processError} from '../../lib/Error';
import useInterval from '../../lib/useInterval';
import BaseDialog from '../generic/BaseDialog';
import ErrorDialog from '../generic/ErrorDialog';
import PlayerPicker from '../controls/PlayerPicker';

// Captains take a turn in a minute or two, so the list is kept fresh
const REFRESH_MS = 5000;

const STATE_COLORS: Record<MapPickBanState, 'info' | 'success' | 'default'> = {
    [MapPickBanState.InProgress]: 'info',
    [MapPickBanState.Completed]: 'success',
    [MapPickBanState.Aborted]: 'default',
};

const STATE_LABELS: Record<MapPickBanState, string> = {
    [MapPickBanState.InProgress]: 'In progress',
    [MapPickBanState.Completed]: 'Completed',
    [MapPickBanState.Aborted]: 'Aborted',
};

// The turns of a session for each number of maps, as the server takes them (MapPickBanSession), captain A first
const TURNS: Record<number, string> = {
    1: 'Six bans; the map left is played.',
    3: 'Two bans, two picks, two bans; the map left is the third.',
    5: 'Two bans, four picks; the map left is the fifth.',
};

// As "2 minutes" or "90 seconds"
function formatSeconds(seconds: number): string {
    if (seconds % 60 === 0) {
        const minutes = seconds / 60;
        return `${minutes} ${minutes === 1 ? 'minute' : 'minutes'}`;
    }
    return `${seconds} ${seconds === 1 ? 'second' : 'seconds'}`;
}

// As "1:05 left"; "time up" once the turn is about to be taken at random
function formatTimeLeft(deadline: string, now: number): string {
    const seconds = Math.ceil((new Date(deadline).getTime() - now) / 1000);
    if (seconds <= 0) {
        return 'time up';
    }
    return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')} left`;
}

function mapsCount(count: number): string {
    return `${count} ${count === 1 ? 'map' : 'maps'}`;
}

function AccountLink({accountId, handle}: { accountId?: number, handle?: string }) {
    return accountId == null
        ? null
        : <Link component={RouterLink} to={`/account/${accountId}`}>{handle ?? accountId}</Link>;
}

function handleOf(session: MapPickBanSession, accountId: number): string {
    const handle = accountId === session.captainAAccountId ? session.captainAHandle : session.captainBHandle;
    return handle ?? String(accountId);
}

function RandomMark() {
    return (
        <Tooltip title="The captain's time ran out">
            <Typography component="span" variant="caption" color="warning.main"> at random</Typography>
        </Tooltip>
    );
}

interface CaptainLineProps {
    session: MapPickBanSession;
    accountId: number;
    handle?: string;
    online: Set<number>;
    now: number;
}

// A captain, and while it is their turn, what to do and how long they have left
function CaptainLine({session, accountId, handle, online, now}: CaptainLineProps) {
    const inProgress = session.state === MapPickBanState.InProgress;
    const theirTurn = inProgress && session.currentCaptainAccountId === accountId;
    return (
        <Stack direction="row" spacing={0.5} alignItems="center" flexWrap="wrap">
            <Typography variant="body2"><AccountLink accountId={accountId} handle={handle}/></Typography>
            {theirTurn && session.currentAction && session.stepDeadline && (
                <Tooltip title={`Taken at random at ${formatDate(session.stepDeadline)}`}>
                    <Typography variant="caption" color="info.main">
                        to {session.currentAction === MapPickBanAction.Ban ? 'ban' : 'pick'},{' '}
                        {formatTimeLeft(session.stepDeadline, now)}
                    </Typography>
                </Tooltip>
            )}
            {inProgress && !online.has(accountId) && (
                <Tooltip title="Asked again at their next login; their time runs on">
                    <Typography variant="caption" color="warning.main">offline</Typography>
                </Tooltip>
            )}
        </Stack>
    );
}

function ChoicesCell({session}: { session: MapPickBanSession }) {
    const chosen = new Set(session.choices.map(choice => choice.map.name));
    const left = session.pool.filter(map => !chosen.has(map.name));
    return (
        <Stack spacing={0.25}>
            <Tooltip title={`Pool: ${session.pool.map(map => map.displayName).join(', ')}`}>
                <Typography variant="caption" color="text.secondary">
                    {session.choices.length} of {session.totalSteps} turns
                </Typography>
            </Tooltip>
            {session.choices.map((choice, i) => (
                <Typography key={i} variant="body2">
                    <Typography component="span" variant="body2"
                                color={choice.action === MapPickBanAction.Ban ? 'error.main' : 'success.main'}>
                        {choice.action === MapPickBanAction.Ban ? 'Ban' : 'Pick'}
                    </Typography>
                    {' '}{choice.map.displayName}
                    <Typography component="span" variant="caption" color="text.secondary">
                        {' '}by {handleOf(session, choice.captainAccountId)}
                    </Typography>
                    {choice.random && <RandomMark/>}
                </Typography>
            ))}
            {session.state === MapPickBanState.InProgress && (
                <Typography variant="caption" color="text.secondary">
                    Left: {left.map(map => map.displayName).join(', ')}
                </Typography>
            )}
        </Stack>
    );
}

// The maps of the match in order: the picks, then the map left
function ResultCell({session}: { session: MapPickBanSession }) {
    if (session.state === MapPickBanState.InProgress) {
        return <Typography variant="body2" color="text.secondary">Not yet</Typography>;
    }
    if (session.state === MapPickBanState.Aborted) {
        return <Typography variant="body2" color="text.secondary">None</Typography>;
    }
    return (
        <Stack spacing={0.25}>
            {session.result.map((map, i) => {
                const pick = session.choices.find(c => c.action === MapPickBanAction.Pick && c.map.name === map.name);
                return (
                    <Typography key={map.name} variant="body2">
                        {i + 1}. {map.displayName}
                        <Typography component="span" variant="caption" color="text.secondary">
                            {pick ? ` picked by ${handleOf(session, pick.captainAccountId)}` : ' the map left'}
                        </Typography>
                        {pick?.random && <RandomMark/>}
                    </Typography>
                );
            })}
        </Stack>
    );
}

// What the admin is told before aborting a session a service started, which the service may be waiting on
function ownerNote(session: MapPickBanSession): string {
    return session.owner ? ` The service ${session.owner.name} started it and may be waiting for the maps.` : '';
}

// Map pick/ban sessions: two captains ban and pick the maps of their match by whispering the Maps chat bot
// (MapPickBanController), the ones services started on the service API included
export default function MapPickBanPage() {
    const [sessions, setSessions] = useState<MapPickBanSession[]>();
    const [settings, setSettings] = useState<MapPickBanSettings>();
    const [onlinePlayers, setOnlinePlayers] = useState<PlayerData[]>([]);
    const [loadError, setLoadError] = useState<EvosError>();
    const [error, setError] = useState<EvosError>();
    // The session being aborted, or 'new' while one is started
    const [busy, setBusy] = useState<string>();
    // For the time the captains have left
    const [now, setNow] = useState(() => Date.now());

    const [captainA, setCaptainA] = useState<number>();
    const [captainB, setCaptainB] = useState<number>();
    // Changed to clear the captain pickers
    const [formKey, setFormKey] = useState(0);
    const [pickCount, setPickCount] = useState<number>();
    // The names of the pool's maps: the default pool until the admin changes it
    const [pool, setPool] = useState<string[]>([]);
    // As typed: the default until the admin changes it
    const [stepTime, setStepTime] = useState('');

    const [aborting, setAborting] = useState<MapPickBanSession>();

    const authHeader = useAuthHeader()();
    const navigate = useNavigate();

    const online = useMemo(() => new Set(onlinePlayers.map(p => p.accountId)), [onlinePlayers]);

    useEffect(() => {
        const abort = new AbortController();
        getMapPickBanSettings(abort, authHeader)
            .then(resp => {
                setSettings(resp.data);
                setPickCount(prev => prev ?? resp.data.pickCounts[0]);
                setPool(resp.data.defaultPool);
                setStepTime(String(resp.data.defaultStepTimeSeconds));
            })
            .catch(e => processError(e, setLoadError, navigate));
        return () => abort.abort();
    }, [authHeader, navigate]);

    const load = useCallback(() => {
        const abort = new AbortController();
        getMapPickBanSessions(abort, authHeader)
            .then(resp => {
                setSessions(resp.data.sessions);
                setLoadError(undefined);
            })
            .catch(e => processError(e, setLoadError, navigate));
        getStatus(authHeader)
            .then(resp => setOnlinePlayers(resp.data.players))
            .catch(() => {});
    }, [authHeader, navigate]);

    useInterval(load, REFRESH_MS);

    const anyInProgress = !!sessions?.some(s => s.state === MapPickBanState.InProgress);
    useInterval(() => setNow(Date.now()), anyInProgress ? 1000 : undefined);

    const togglePoolMap = (name: string) => {
        // In the order of the settings' maps
        setPool(prev => settings?.maps
            .map(map => map.name)
            .filter(n => n === name ? !prev.includes(n) : prev.includes(n)) ?? prev);
    };

    const isDefaultPool = !!settings
        && pool.length === settings.defaultPool.length
        && settings.defaultPool.every(name => pool.includes(name));
    const poolValid = !!settings && pool.length === settings.poolSize;
    const stepTimeSeconds = Number(stepTime);
    const stepTimeValid = stepTime.trim() !== ''
        && Number.isInteger(stepTimeSeconds)
        && (!settings
            || (stepTimeSeconds >= settings.minStepTimeSeconds && stepTimeSeconds <= settings.maxStepTimeSeconds));
    const sameCaptain = captainA !== undefined && captainA === captainB;
    const canStart = captainA !== undefined && captainB !== undefined && !sameCaptain && pickCount !== undefined
        && poolValid && stepTimeValid && busy !== 'new';

    // The number of maps, the pool and the time stay, for the next session
    const handleStart = () => {
        if (!canStart || captainA === undefined || captainB === undefined || pickCount === undefined) return;
        setBusy('new');
        startMapPickBan(new AbortController(), authHeader, {
            captainAAccountId: captainA,
            captainBAccountId: captainB,
            pickCount,
            maps: pool,
            stepTimeSeconds,
        })
            .then(resp => {
                setSessions(prev => [resp.data, ...(prev ?? [])]);
                setCaptainA(undefined);
                setCaptainB(undefined);
                setFormKey(key => key + 1);
            })
            .catch(e => processError(e, setError, navigate))
            .finally(() => setBusy(undefined));
    };

    // A refusal reloads the list: it was likely stale
    const handleAbort = (session: MapPickBanSession) => {
        setBusy(session.id);
        abortMapPickBan(new AbortController(), authHeader, session.id)
            .then(resp => setSessions(prev => prev?.map(s => s.id === resp.data.id ? resp.data : s)))
            .catch(e => {
                processError(e, setError, navigate);
                load();
            })
            .finally(() => setBusy(undefined));
    };

    const offlineNote = (accountId?: number) => accountId !== undefined && !online.has(accountId) && (
        <Typography variant="caption" color="warning.main">Not online: a session starts only with both captains
            online</Typography>
    );

    return (
        <Box sx={{width: '100%', display: 'flex', flexDirection: 'column', gap: 3}}>
            {error && <ErrorDialog error={error} onDismiss={() => setError(undefined)}/>}
            <BaseDialog
                title={aborting && `Abort the pick/ban of ${handleOf(aborting, aborting.captainAAccountId)} `
                    + `and ${handleOf(aborting, aborting.captainBAccountId)}?`}
                content={'The bot tells both teams it was aborted. Its bans and picks give no maps, and the captains '
                    + 'are free for another session.' + (aborting ? ownerNote(aborting) : '')}
                dismissText="Keep it"
                acceptText="Abort it"
                onAccept={() => {
                    if (aborting) handleAbort(aborting);
                    setAborting(undefined);
                }}
                onDismiss={() => setAborting(undefined)}
            />

            {/* Header */}
            <Box
                sx={{
                    display: 'flex',
                    flexDirection: {xs: 'column', md: 'row'},
                    justifyContent: 'space-between',
                    alignItems: {xs: 'flex-start', md: 'center'},
                    gap: 2,
                    pb: 2,
                    borderBottom: '1px solid',
                    borderColor: 'divider',
                }}
            >
                <Box>
                    <Box sx={{display: 'flex', alignItems: 'center', gap: 1.5, mb: 0.5}}>
                        <MapRoundedIcon color="primary" sx={{fontSize: 32}}/>
                        <Typography variant="h4" component="h1" sx={{fontWeight: 700, letterSpacing: '-0.5px'}}>
                            Pick/Ban
                        </Typography>
                    </Box>
                    <Typography variant="body2" color="text.secondary">
                        The maps of a match, banned and picked by the two teams' captains in the game. The Maps bot
                        whispers each captain in turn the maps left, and they whisper back a number or a map name. A
                        captain has a time limit for each turn; a turn not taken in time is taken at random. The bot
                        tells both teams each ban and pick, and the maps of the match at the end. Both captains must
                        be online to start, and in no other session; a captain who logs out is asked again at login. A
                        finished session is listed for a day. Services start sessions too, on the service API: those
                        are listed here as well, with the service that started them.
                    </Typography>
                </Box>
                <Button variant="outlined" size="small" startIcon={<RefreshRoundedIcon/>} onClick={load}>
                    Refresh
                </Button>
            </Box>

            {loadError && (
                <Alert severity="error" onClose={() => setLoadError(undefined)}>
                    Failed to load the sessions: {loadError.text}
                </Alert>
            )}

            {/* New session */}
            <Card variant="outlined" sx={{p: 2}}>
                <Stack spacing={2}>
                    <Typography variant="h6">New session</Typography>
                    <Stack direction={{xs: 'column', md: 'row'}} spacing={2}>
                        <Stack spacing={0.5} sx={{flex: 1, maxWidth: 400}}>
                            <PlayerPicker
                                key={`a-${formKey}`}
                                label="Captain A (bans first)"
                                onChange={setCaptainA}
                                onlineOptions={onlinePlayers}
                                authHeader={authHeader}
                            />
                            {offlineNote(captainA)}
                        </Stack>
                        <Stack spacing={0.5} sx={{flex: 1, maxWidth: 400}}>
                            <PlayerPicker
                                key={`b-${formKey}`}
                                label="Captain B"
                                onChange={setCaptainB}
                                onlineOptions={onlinePlayers}
                                authHeader={authHeader}
                            />
                            {sameCaptain
                                ? <Typography variant="caption" color="error.main">The captains must be two
                                    players</Typography>
                                : offlineNote(captainB)}
                        </Stack>
                    </Stack>
                    <Stack spacing={0.5}>
                        <ToggleButtonGroup
                            exclusive
                            size="small"
                            value={pickCount ?? null}
                            onChange={(_, value: number | null) => value !== null && setPickCount(value)}
                        >
                            {settings?.pickCounts.map(count => (
                                <ToggleButton key={count} value={count}>{mapsCount(count)}</ToggleButton>
                            ))}
                        </ToggleButtonGroup>
                        {pickCount !== undefined && (
                            <Typography variant="caption" color="text.secondary">
                                {TURNS[pickCount] ?? ''} The captains take turns, A first.
                            </Typography>
                        )}
                    </Stack>
                    <Stack spacing={1}>
                        <Typography variant="subtitle2">
                            Pool{' '}
                            <Typography component="span" variant="caption"
                                        color={poolValid ? 'success.main' : 'warning.main'}>
                                {pool.length} of {settings?.poolSize} maps
                            </Typography>
                            {settings && !isDefaultPool && (
                                <Button size="small" sx={{ml: 1}} onClick={() => setPool(settings.defaultPool)}>
                                    Default pool
                                </Button>
                            )}
                        </Typography>
                        <Stack direction="row" spacing={1} useFlexGap flexWrap="wrap">
                            {settings?.maps.map(map => {
                                const inPool = pool.includes(map.name);
                                return (
                                    <Tooltip key={map.name} title={map.name}>
                                        <Chip
                                            label={map.displayName}
                                            color={inPool ? 'primary' : 'default'}
                                            variant={inPool ? 'filled' : 'outlined'}
                                            onClick={() => togglePoolMap(map.name)}
                                        />
                                    </Tooltip>
                                );
                            })}
                        </Stack>
                    </Stack>
                    <TextField
                        label="Seconds for each turn"
                        value={stepTime}
                        onChange={e => setStepTime(e.target.value)}
                        error={!!settings && !stepTimeValid}
                        helperText={settings
                            ? `From ${formatSeconds(settings.minStepTimeSeconds)} `
                            + `to ${formatSeconds(settings.maxStepTimeSeconds)}`
                            : ''}
                        type="number"
                        size="small"
                        slotProps={{htmlInput: {min: 0}}}
                        sx={{width: 240}}
                    />
                    <Box>
                        <Button variant="contained" disabled={!canStart} onClick={handleStart}>Start</Button>
                    </Box>
                </Stack>
            </Card>

            {/* Sessions */}
            <Card variant="outlined">
                {sessions === undefined
                    ? <Typography sx={{p: 2}} color="text.secondary">Loading...</Typography>
                    : sessions.length === 0
                        ? <Typography sx={{p: 2}} color="text.secondary">No sessions.</Typography>
                        : <TableContainer>
                            <Table size="small">
                                <TableHead>
                                    <TableRow>
                                        <TableCell>Captains</TableCell>
                                        <TableCell>Bans and picks</TableCell>
                                        <TableCell>Maps</TableCell>
                                        <TableCell>State</TableCell>
                                        <TableCell>Started</TableCell>
                                        <TableCell/>
                                    </TableRow>
                                </TableHead>
                                <TableBody>
                                    {sessions.map(session => {
                                        const inProgress = session.state === MapPickBanState.InProgress;
                                        return (
                                            <TableRow key={session.id} sx={{verticalAlign: 'top'}}>
                                                <TableCell>
                                                    <CaptainLine session={session} now={now} online={online}
                                                                 accountId={session.captainAAccountId}
                                                                 handle={session.captainAHandle}/>
                                                    <CaptainLine session={session} now={now} online={online}
                                                                 accountId={session.captainBAccountId}
                                                                 handle={session.captainBHandle}/>
                                                    <Typography variant="caption" color="text.secondary">
                                                        {mapsCount(session.pickCount)},{' '}
                                                        {formatSeconds(session.stepTimeSeconds)} a turn
                                                    </Typography>
                                                </TableCell>
                                                <TableCell>
                                                    <ChoicesCell session={session}/>
                                                </TableCell>
                                                <TableCell>
                                                    <ResultCell session={session}/>
                                                </TableCell>
                                                <TableCell>
                                                    <Chip size="small" label={STATE_LABELS[session.state]}
                                                          color={STATE_COLORS[session.state]}/>
                                                    {session.finishedAt && (
                                                        <Tooltip title={formatDate(session.finishedAt)}>
                                                            <Typography variant="caption" color="text.secondary"
                                                                        component="div">
                                                                {formatRelativeTime(session.finishedAt)}
                                                            </Typography>
                                                        </Tooltip>
                                                    )}
                                                </TableCell>
                                                <TableCell>
                                                    <Tooltip title={formatDate(session.startedAt)}>
                                                        <Typography variant="body2">
                                                            {formatRelativeTime(session.startedAt)}
                                                        </Typography>
                                                    </Tooltip>
                                                    {session.startedByAccountId != null && (
                                                        <Typography variant="caption" color="text.secondary">
                                                            by <AccountLink accountId={session.startedByAccountId}
                                                                            handle={session.startedByHandle}/>
                                                        </Typography>
                                                    )}
                                                    {session.owner && (
                                                        <Typography variant="caption" color="text.secondary">
                                                            by the service{' '}
                                                            <Tooltip title={`Service token ${session.owner.id}`}>
                                                                <Link component={RouterLink} to="/service-tokens">
                                                                    {session.owner.name}
                                                                </Link>
                                                            </Tooltip>
                                                        </Typography>
                                                    )}
                                                </TableCell>
                                                <TableCell align="right">
                                                    {inProgress && (
                                                        <Button size="small" color="error"
                                                                disabled={busy === session.id}
                                                                onClick={() => setAborting(session)}>
                                                            Abort
                                                        </Button>
                                                    )}
                                                </TableCell>
                                            </TableRow>
                                        );
                                    })}
                                </TableBody>
                            </Table>
                        </TableContainer>
                }
            </Card>
        </Box>
    );
}
