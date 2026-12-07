import React, {useCallback, useEffect, useMemo, useState} from 'react';
import {
    Alert,
    Avatar,
    Box,
    Button,
    Card,
    Chip,
    Dialog,
    DialogActions,
    DialogContent,
    DialogContentText,
    DialogTitle,
    Link,
    MenuItem,
    Stack,
    Table,
    TableBody,
    TableCell,
    TableContainer,
    TableHead,
    TableRow,
    TextField,
    Tooltip,
    Typography,
} from '@mui/material';
import {Link as RouterLink, useNavigate} from 'react-router-dom';
import {useAuthHeader} from 'react-auth-kit';
import EmojiEventsRoundedIcon from '@mui/icons-material/EmojiEventsRounded';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import {
    activateEvent,
    cancelEvent,
    CharacterType,
    completeEvent,
    createEvent,
    EventMatch,
    EventMatchOutcome,
    EventPlayer,
    EventPlayerRequest,
    EventSubType,
    formatRelativeTime,
    getEvents,
    getEventSubTypes,
    getStatus,
    MatchEvent,
    MatchEventState,
    PlayerData,
    startEventMatch,
} from '../../lib/Evos';
import {EvosError, processError} from '../../lib/Error';
import {characterIcon} from '../../lib/Resources';
import useInterval from '../../lib/useInterval';
import BaseDialog from '../generic/BaseDialog';
import ErrorDialog from '../generic/ErrorDialog';
import PlayerPicker from '../controls/PlayerPicker';
import CharacterPicker from '../controls/CharacterPicker';

const REFRESH_MS = 10000;

// The start dialog's choice of no map in particular
const POOL_MAP = '__pool__';

const STATE_COLORS: Record<MatchEventState, 'default' | 'info' | 'success' | 'error'> = {
    [MatchEventState.Pending]: 'default',
    [MatchEventState.Active]: 'info',
    [MatchEventState.InProgress]: 'success',
    [MatchEventState.Completed]: 'default',
    [MatchEventState.Cancelled]: 'error',
};

const STATE_LABELS: Record<MatchEventState, string> = {
    [MatchEventState.Pending]: 'Pending',
    [MatchEventState.Active]: 'Active',
    [MatchEventState.InProgress]: 'Match in progress',
    [MatchEventState.Completed]: 'Completed',
    [MatchEventState.Cancelled]: 'Cancelled',
};

const OUTCOME_LABELS: Record<EventMatchOutcome, string> = {
    [EventMatchOutcome.InProgress]: 'In progress',
    [EventMatchOutcome.TeamAWon]: 'Team A won',
    [EventMatchOutcome.TeamBWon]: 'Team B won',
    [EventMatchOutcome.Tie]: 'Tie',
    [EventMatchOutcome.NoResult]: 'No result',
    [EventMatchOutcome.Cancelled]: 'Cancelled',
};

function isFinished(ev: MatchEvent): boolean {
    return ev.state === MatchEventState.Completed || ev.state === MatchEventState.Cancelled;
}

function shortSubType(name: string): string {
    return name.replace(/@SubTypes$/, '');
}

// A place in a team being put together: a player, if picked, and the characters they are given
interface Slot {
    accountId?: number;
    characters: CharacterType[];
}

function resize(slots: Slot[], size: number): Slot[] {
    return Array.from({length: size}, (_, i) => slots[i] ?? {characters: []});
}

// How many characters the team's players control: one each, or as many as they are given
function characterCount(slots: Slot[]): number {
    return slots.reduce((count, slot) => slot.accountId === undefined ? count : count + Math.max(1, slot.characters.length), 0);
}

function toRequest(slots: Slot[]): EventPlayerRequest[] {
    return slots.flatMap(slot => slot.accountId === undefined ? [] : [{accountId: slot.accountId, characters: slot.characters}]);
}

// An action the admin is asked to confirm
interface Confirmation {
    title: string;
    content: string;
    act: () => void;
}

interface TeamEditorProps {
    title: string;
    slots: Slot[];
    onChange: (update: (slots: Slot[]) => Slot[]) => void;
    characters: number;
    charactersPerPlayer: number;
    formKey: number;
    onlinePlayers: PlayerData[];
    authHeader: string;
}

function TeamEditor({title, slots, onChange, characters, charactersPerPlayer, formKey, onlinePlayers, authHeader}: TeamEditorProps) {
    const count = characterCount(slots);
    const taken = slots.flatMap(slot => slot.characters);
    const set = (index: number, change: Partial<Slot>) =>
        onChange(prev => prev.map((slot, i) => i === index ? {...slot, ...change} : slot));

    return (
        <Stack spacing={1} sx={{flex: 1, minWidth: 320}}>
            <Typography variant="subtitle2">
                {title}{' '}
                <Typography component="span" variant="caption" color={count === characters ? 'success.main' : 'warning.main'}>
                    {count} of {characters} characters
                </Typography>
            </Typography>
            {slots.map((slot, i) => (
                <Stack key={i} direction="row" spacing={1}>
                    <PlayerPicker
                        key={`${formKey}-${i}`}
                        label={i === 0 ? 'Captain' : `Player ${i + 1}`}
                        onChange={accountId => set(i, {accountId})}
                        onlineOptions={onlinePlayers}
                        authHeader={authHeader}
                        sx={{flex: 1}}
                    />
                    <CharacterPicker
                        characters={slot.characters}
                        onChange={picked => set(i, {characters: picked})}
                        max={charactersPerPlayer}
                        taken={taken}
                        label="Characters (optional)"
                        sx={{flex: 1}}
                    />
                </Stack>
            ))}
        </Stack>
    );
}

function TeamCell({players, online}: { players: EventPlayer[], online?: Set<number> }) {
    return (
        <Stack spacing={0.5}>
            {players.map((player, i) => (
                <Stack key={player.accountId} direction="row" spacing={0.5} alignItems="center" flexWrap="wrap">
                    <Link component={RouterLink} to={`/account/${player.accountId}`} variant="body2">{player.handle}</Link>
                    {i === 0 && <Typography variant="caption" color="text.secondary">captain</Typography>}
                    {online && !online.has(player.accountId) &&
                        <Typography variant="caption" color="warning.main">offline</Typography>}
                    {player.characters.length === 0
                        ? <Typography variant="caption" color="text.secondary">(their selection)</Typography>
                        : player.characters.map(character => (
                            <Tooltip key={character} title={character}>
                                <Avatar src={characterIcon(character)} sx={{width: 20, height: 20}}/>
                            </Tooltip>
                        ))}
                </Stack>
            ))}
        </Stack>
    );
}

function MatchLine({match, number, mapName}: { match: EventMatch, number: number, mapName?: string }) {
    const score = `${match.teamAPoints}–${match.teamBPoints}`;
    const where = mapName ? ` · ${mapName}` : '';
    if (match.outcome === EventMatchOutcome.InProgress) {
        return (
            <Tooltip title={match.processCode ?? ''}>
                <Typography variant="body2" color="success.main">
                    #{number} {match.gameStatus ?? 'Starting'} · turn {match.turns} · {score}{where}
                </Typography>
            </Tooltip>
        );
    }
    const played = match.outcome !== EventMatchOutcome.Cancelled && match.turns > 0;
    return (
        <Tooltip title={match.processCode ?? ''}>
            <Typography variant="body2" color="text.secondary">
                #{number} {OUTCOME_LABELS[match.outcome] ?? match.outcome}{played ? ` ${score}, ${match.turns} turns` : ''}{where}
            </Typography>
        </Tooltip>
    );
}

// What the admin is told before finishing an event a service created, which the service may still be running
function ownerNote(ev: MatchEvent): string {
    return ev.owner ? ` The service ${ev.owner.name} created it and may be running it.` : '';
}

// Match events: two fixed teams playing matches against each other, run by hand (MatchEventController), the ones
// services created on the service API included
export default function EventsPage() {
    const [events, setEvents] = useState<MatchEvent[]>();
    const [subTypes, setSubTypes] = useState<EventSubType[]>([]);
    const [onlinePlayers, setOnlinePlayers] = useState<PlayerData[]>([]);
    const [loadError, setLoadError] = useState<EvosError>();
    const [error, setError] = useState<EvosError>();
    // The event being acted on, or 'new' while one is created
    const [busy, setBusy] = useState<string>();

    const [name, setName] = useState('');
    const [subTypeName, setSubTypeName] = useState<string>();
    const [teamA, setTeamA] = useState<Slot[]>([]);
    const [teamB, setTeamB] = useState<Slot[]>([]);
    // Changed to clear the player pickers
    const [formKey, setFormKey] = useState(0);

    const [confirmation, setConfirmation] = useState<Confirmation>();
    // The event whose match the admin is starting, and the map picked
    const [starting, setStarting] = useState<MatchEvent>();
    const [startMap, setStartMap] = useState(POOL_MAP);

    const authHeader = useAuthHeader()();
    const navigate = useNavigate();

    const subType = subTypes.find(st => st.name === subTypeName);
    const online = useMemo(() => new Set(onlinePlayers.map(p => p.accountId)), [onlinePlayers]);
    const mapNames = useMemo(
        () => new Map(subTypes.flatMap(st => st.maps.map(map => [map.name, map.displayName] as [string, string]))),
        [subTypes]);

    useEffect(() => {
        const abort = new AbortController();
        getEventSubTypes(abort, authHeader)
            .then(resp => {
                setSubTypes(resp.data.subTypes);
                setSubTypeName(prev => prev ?? resp.data.subTypes[0]?.name);
            })
            .catch(e => processError(e, setLoadError, navigate));
        return () => abort.abort();
    }, [authHeader, navigate]);

    // A team has a place for each of the sub type's characters: a player given several takes up more than one
    useEffect(() => {
        if (!subType) return;
        setTeamA(prev => resize(prev, subType.teamACharacters));
        setTeamB(prev => resize(prev, subType.teamBCharacters));
    }, [subType]);

    const load = useCallback(() => {
        const abort = new AbortController();
        getEvents(abort, authHeader)
            .then(resp => {
                setEvents(resp.data.events);
                setLoadError(undefined);
            })
            .catch(e => processError(e, setLoadError, navigate));
        getStatus(authHeader)
            .then(resp => setOnlinePlayers(resp.data.players))
            .catch(() => {});
    }, [authHeader, navigate]);

    useInterval(load, REFRESH_MS);

    // The event as the server has it after an action. A refused action reloads the list: it was likely stale.
    const act = (id: string, action: (abort: AbortController) => Promise<{ data: MatchEvent }>, onDone?: () => void) => {
        setBusy(id);
        action(new AbortController())
            .then(resp => {
                const ev = resp.data;
                setEvents(prev => prev?.some(e => e.id === ev.id)
                    ? prev.map(e => e.id === ev.id ? ev : e)
                    : [...(prev ?? []), ev]);
                onDone?.();
            })
            .catch(e => {
                processError(e, setError, navigate);
                load();
            })
            .finally(() => setBusy(undefined));
    };

    const teamARequest = toRequest(teamA);
    const teamBRequest = toRequest(teamB);
    const canCreate = !!name.trim() && !!subType && teamARequest.length > 0 && teamBRequest.length > 0 && busy !== 'new';

    const handleCreate = () => {
        if (!canCreate || !subType) return;
        act('new', abort => createEvent(abort, authHeader, {
            name: name.trim(),
            subType: subType.name,
            teamA: teamARequest,
            teamB: teamBRequest,
        }), () => {
            setName('');
            setTeamA(resize([], subType.teamACharacters));
            setTeamB(resize([], subType.teamBCharacters));
            setFormKey(key => key + 1);
        });
    };

    const handleStart = () => {
        if (!starting) return;
        const id = starting.id;
        const map = startMap === POOL_MAP ? undefined : startMap;
        setStarting(undefined);
        act(id, abort => startEventMatch(abort, authHeader, id, map));
    };

    const confirmComplete = (ev: MatchEvent) => setConfirmation({
        title: `Complete ${ev.name}?`,
        content: 'Its players are unblocked and free to leave their team groups. No more matches can be started.'
            + ownerNote(ev),
        act: () => act(ev.id, abort => completeEvent(abort, authHeader, ev.id)),
    });

    const confirmCancel = (ev: MatchEvent) => setConfirmation({
        title: `Cancel ${ev.name}?`,
        content: (ev.state === MatchEventState.InProgress ? 'The match being played ends with no result. ' : '')
            + 'Its players are unblocked and free to leave their team groups. No more matches can be started.'
            + ownerNote(ev),
        act: () => act(ev.id, abort => cancelEvent(abort, authHeader, ev.id)),
    });

    const startingMaps = subTypes.find(st => st.name === starting?.subType)?.maps ?? [];
    const charactersPerPlayer = subType ? Math.max(1, ...subType.charactersPerPlayer) : 1;

    return (
        <Box sx={{width: '100%', display: 'flex', flexDirection: 'column', gap: 3}}>
            {error && <ErrorDialog error={error} onDismiss={() => setError(undefined)}/>}
            <BaseDialog
                title={confirmation?.title}
                content={confirmation?.content}
                acceptText="Yes"
                dismissText="No"
                onAccept={() => {
                    confirmation?.act();
                    setConfirmation(undefined);
                }}
                onDismiss={() => setConfirmation(undefined)}
            />
            <Dialog open={!!starting} onClose={() => setStarting(undefined)} fullWidth maxWidth="xs">
                <DialogTitle>Start a match of {starting?.name}</DialogTitle>
                <DialogContent>
                    <DialogContentText>
                        Every player must be online and out of any game. The match is unrated, and leaving it does
                        not get a player a queue penalty.
                    </DialogContentText>
                    <TextField
                        select
                        label="Map"
                        value={startMap}
                        onChange={e => setStartMap(e.target.value)}
                        size="small"
                        fullWidth
                        sx={{mt: 2}}
                    >
                        <MenuItem value={POOL_MAP}>Random from the pool</MenuItem>
                        {startingMaps.map(map => <MenuItem key={map.name} value={map.name}>{map.displayName}</MenuItem>)}
                    </TextField>
                </DialogContent>
                <DialogActions>
                    <Button onClick={() => setStarting(undefined)}>Cancel</Button>
                    <Button variant="contained" onClick={handleStart}>Start</Button>
                </DialogActions>
            </Dialog>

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
                        <EmojiEventsRoundedIcon color="primary" sx={{fontSize: 32}}/>
                        <Typography variant="h4" component="h1" sx={{fontWeight: 700, letterSpacing: '-0.5px'}}>
                            Match Events
                        </Typography>
                    </Box>
                    <Typography variant="body2" color="text.secondary">
                        Two fixed teams playing unrated matches against each other. Once an event is active, its players
                        are kept out of other games and in their team's group until it is completed or cancelled.
                    </Typography>
                </Box>
                <Button variant="outlined" size="small" startIcon={<RefreshRoundedIcon/>} onClick={load}>
                    Refresh
                </Button>
            </Box>

            {loadError && (
                <Alert severity="error" onClose={() => setLoadError(undefined)}>
                    Failed to load events: {loadError.text}
                </Alert>
            )}

            {/* New event */}
            <Card variant="outlined" sx={{p: 2}}>
                <Stack spacing={2}>
                    <Typography variant="h6">New event</Typography>
                    <Stack direction={{xs: 'column', md: 'row'}} spacing={2}>
                        <TextField
                            label="Name"
                            value={name}
                            onChange={e => setName(e.target.value)}
                            size="small"
                            sx={{flex: 1}}
                        />
                        <TextField
                            select
                            label="Sub type"
                            value={subTypeName ?? ''}
                            onChange={e => setSubTypeName(e.target.value)}
                            size="small"
                            sx={{flex: 1}}
                        >
                            {subTypes.map(st => (
                                <MenuItem key={st.name} value={st.name}>
                                    {shortSubType(st.name)} ({st.teamACharacters}v{st.teamBCharacters})
                                </MenuItem>
                            ))}
                        </TextField>
                    </Stack>
                    {subType && (
                        <Stack direction={{xs: 'column', lg: 'row'}} spacing={3}>
                            <TeamEditor
                                title="Team A"
                                slots={teamA}
                                onChange={setTeamA}
                                characters={subType.teamACharacters}
                                charactersPerPlayer={charactersPerPlayer}
                                formKey={formKey}
                                onlinePlayers={onlinePlayers}
                                authHeader={authHeader}
                            />
                            <TeamEditor
                                title="Team B"
                                slots={teamB}
                                onChange={setTeamB}
                                characters={subType.teamBCharacters}
                                charactersPerPlayer={charactersPerPlayer}
                                formKey={formKey}
                                onlinePlayers={onlinePlayers}
                                authHeader={authHeader}
                            />
                        </Stack>
                    )}
                    <Typography variant="caption" color="text.secondary">
                        {'The first player of a team leads its group. A player given no characters plays the one they '
                            + 'have selected when a match starts.'}
                        {subType && subType.charactersPerPlayer.length > 1
                            && ` A player can be given ${subType.charactersPerPlayer.join(', ')} characters and controls `
                            + 'them all, their own first.'}
                    </Typography>
                    <Box>
                        <Button variant="contained" disabled={!canCreate} onClick={handleCreate}>Create event</Button>
                    </Box>
                </Stack>
            </Card>

            {/* Events */}
            <Card variant="outlined">
                {events === undefined
                    ? <Typography sx={{p: 2}} color="text.secondary">Loading...</Typography>
                    : events.length === 0
                        ? <Typography sx={{p: 2}} color="text.secondary">No events. Finished ones are listed for a day.</Typography>
                        : <TableContainer>
                            <Table size="small">
                                <TableHead>
                                    <TableRow>
                                        <TableCell>Event</TableCell>
                                        <TableCell>State</TableCell>
                                        <TableCell>Team A</TableCell>
                                        <TableCell>Team B</TableCell>
                                        <TableCell>Matches</TableCell>
                                        <TableCell/>
                                    </TableRow>
                                </TableHead>
                                <TableBody>
                                    {events.map(ev => {
                                        const finished = isFinished(ev);
                                        const disabled = busy === ev.id;
                                        return (
                                            <TableRow key={ev.id}>
                                                <TableCell>
                                                    <Typography variant="body2" sx={{fontWeight: 600}}>{ev.name}</Typography>
                                                    <Typography variant="caption" color="text.secondary">
                                                        {shortSubType(ev.subType)} · created {formatRelativeTime(ev.createdAt)}
                                                    </Typography>
                                                    {ev.owner && (
                                                        <Typography variant="caption" color="text.secondary" component="div">
                                                            by the service{' '}
                                                            <Tooltip title={`Service token ${ev.owner.id}`}>
                                                                <Link component={RouterLink} to="/service-tokens">{ev.owner.name}</Link>
                                                            </Tooltip>
                                                        </Typography>
                                                    )}
                                                </TableCell>
                                                <TableCell>
                                                    <Chip size="small" label={STATE_LABELS[ev.state] ?? ev.state} color={STATE_COLORS[ev.state]}/>
                                                </TableCell>
                                                <TableCell>
                                                    <TeamCell players={ev.teamA} online={finished ? undefined : online}/>
                                                </TableCell>
                                                <TableCell>
                                                    <TeamCell players={ev.teamB} online={finished ? undefined : online}/>
                                                </TableCell>
                                                <TableCell>
                                                    {ev.matches.length === 0
                                                        ? <Typography variant="body2" color="text.secondary">None yet</Typography>
                                                        : ev.matches.map((match, i) => (
                                                            <MatchLine
                                                                key={i}
                                                                match={match}
                                                                number={i + 1}
                                                                mapName={match.map && (mapNames.get(match.map) ?? match.map)}
                                                            />
                                                        ))}
                                                </TableCell>
                                                <TableCell>
                                                    <Stack direction="row" spacing={1} justifyContent="flex-end">
                                                        {ev.state === MatchEventState.Pending && (
                                                            <Button size="small" variant="outlined" disabled={disabled}
                                                                    onClick={() => act(ev.id, abort => activateEvent(abort, authHeader, ev.id))}>
                                                                Activate
                                                            </Button>
                                                        )}
                                                        {ev.state === MatchEventState.Active && (
                                                            <Button size="small" variant="contained" disabled={disabled}
                                                                    onClick={() => {
                                                                        setStartMap(POOL_MAP);
                                                                        setStarting(ev);
                                                                    }}>
                                                                Start match
                                                            </Button>
                                                        )}
                                                        {ev.state === MatchEventState.Active && (
                                                            <Button size="small" variant="outlined" disabled={disabled}
                                                                    onClick={() => confirmComplete(ev)}>
                                                                Complete
                                                            </Button>
                                                        )}
                                                        {!finished && (
                                                            <Button size="small" color="error" disabled={disabled}
                                                                    onClick={() => confirmCancel(ev)}>
                                                                Cancel
                                                            </Button>
                                                        )}
                                                    </Stack>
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
