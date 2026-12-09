import React, {useCallback, useEffect, useMemo, useState} from 'react';
import {
    Alert,
    Box,
    Button,
    Card,
    Chip,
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
import QuestionAnswerRoundedIcon from '@mui/icons-material/QuestionAnswerRounded';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import {
    cancelConfirmationPrompt,
    ConfirmationPrompt,
    ConfirmationPromptSettings,
    ConfirmationPromptState,
    createConfirmationPrompt,
    formatDate,
    formatRelativeTime,
    getConfirmationPrompts,
    getConfirmationPromptSettings,
    getStatus,
    PlayerData,
} from '../../lib/Evos';
import {EvosError, processError} from '../../lib/Error';
import useInterval from '../../lib/useInterval';
import BaseDialog from '../generic/BaseDialog';
import ErrorDialog from '../generic/ErrorDialog';
import PlayerPicker from '../controls/PlayerPicker';

// Players answer in the game, so the list is kept fresh
const REFRESH_MS = 10000;

const STATE_COLORS: Record<ConfirmationPromptState, 'info' | 'success' | 'error' | 'default'> = {
    [ConfirmationPromptState.Pending]: 'info',
    [ConfirmationPromptState.Confirmed]: 'success',
    [ConfirmationPromptState.Declined]: 'error',
    [ConfirmationPromptState.Cancelled]: 'default',
    [ConfirmationPromptState.Expired]: 'default',
};

// What a lifetime is given in
const UNITS = [
    {minutes: 1, one: 'minute', many: 'minutes'},
    {minutes: 60, one: 'hour', many: 'hours'},
    {minutes: 24 * 60, one: 'day', many: 'days'},
];

// The largest unit the minutes are a whole number of
function unitOf(minutes: number) {
    return [...UNITS].reverse().find(unit => minutes % unit.minutes === 0) ?? UNITS[0];
}

// As "1 day" or "90 minutes"
function formatLifetime(minutes: number): string {
    const unit = unitOf(minutes);
    const count = minutes / unit.minutes;
    return `${count} ${count === 1 ? unit.one : unit.many}`;
}

function AccountLink({accountId, handle}: { accountId?: number, handle?: string }) {
    return accountId == null
        ? null
        : <Link component={RouterLink} to={`/account/${accountId}`}>{handle ?? accountId}</Link>;
}

// What the admin is told before cancelling a prompt a service created, which the service may be waiting on
function ownerNote(prompt: ConfirmationPrompt): string {
    return prompt.owner ? ` The service ${prompt.owner.name} created it and may be waiting for the answer.` : '';
}

// Confirmation prompts: yes/no questions the Confirm chat bot whispers to a player (ConfirmationPromptController), the
// ones services created on the service API included
export default function PromptsPage() {
    const [prompts, setPrompts] = useState<ConfirmationPrompt[]>();
    const [settings, setSettings] = useState<ConfirmationPromptSettings>();
    const [onlinePlayers, setOnlinePlayers] = useState<PlayerData[]>([]);
    const [loadError, setLoadError] = useState<EvosError>();
    const [error, setError] = useState<EvosError>();
    // The prompt being cancelled, or 'new' while one is created
    const [busy, setBusy] = useState<string>();

    const [accountId, setAccountId] = useState<number>();
    const [text, setText] = useState('');
    // As typed, in the unit picked: the default until the admin changes it
    const [lifetime, setLifetime] = useState('');
    const [unitMinutes, setUnitMinutes] = useState(UNITS[0].minutes);

    const [cancelling, setCancelling] = useState<ConfirmationPrompt>();

    const authHeader = useAuthHeader()();
    const navigate = useNavigate();

    const online = useMemo(() => new Set(onlinePlayers.map(p => p.accountId)), [onlinePlayers]);

    useEffect(() => {
        const abort = new AbortController();
        getConfirmationPromptSettings(abort, authHeader)
            .then(resp => {
                setSettings(resp.data);
                const unit = unitOf(resp.data.defaultLifetimeMinutes);
                setLifetime(String(resp.data.defaultLifetimeMinutes / unit.minutes));
                setUnitMinutes(unit.minutes);
            })
            .catch(e => processError(e, setLoadError, navigate));
        return () => abort.abort();
    }, [authHeader, navigate]);

    const load = useCallback(() => {
        const abort = new AbortController();
        getConfirmationPrompts(abort, authHeader)
            .then(resp => {
                setPrompts(resp.data.prompts);
                setLoadError(undefined);
            })
            .catch(e => processError(e, setLoadError, navigate));
        getStatus(authHeader)
            .then(resp => setOnlinePlayers(resp.data.players))
            .catch(() => {});
    }, [authHeader, navigate]);

    useInterval(load, REFRESH_MS);

    const trimmed = text.trim();
    const textTooLong = !!settings && trimmed.length > settings.maxTextLength;
    // A fraction of a larger unit is fine as long as it is whole minutes
    const lifetimeMinutes = Number(lifetime) * unitMinutes;
    const lifetimeValid = lifetime.trim() !== ''
        && Number.isInteger(lifetimeMinutes)
        && (!settings
            || (lifetimeMinutes >= settings.minLifetimeMinutes && lifetimeMinutes <= settings.maxLifetimeMinutes));
    const canCreate = accountId !== undefined && !!trimmed && !textTooLong && lifetimeValid && busy !== 'new';

    // The player and the lifetime stay, for the next prompt
    const handleCreate = () => {
        if (!canCreate || accountId === undefined) return;
        setBusy('new');
        createConfirmationPrompt(new AbortController(), authHeader, {accountId, text: trimmed, lifetimeMinutes})
            .then(resp => {
                setPrompts(prev => [resp.data, ...(prev ?? [])]);
                setText('');
            })
            .catch(e => processError(e, setError, navigate))
            .finally(() => setBusy(undefined));
    };

    // A refusal reloads the list: it was likely stale
    const handleCancel = (prompt: ConfirmationPrompt) => {
        setBusy(prompt.id);
        cancelConfirmationPrompt(new AbortController(), authHeader, prompt.id)
            .then(resp => setPrompts(prev => prev?.map(p => p.id === resp.data.id ? resp.data : p)))
            .catch(e => {
                processError(e, setError, navigate);
                load();
            })
            .finally(() => setBusy(undefined));
    };

    return (
        <Box sx={{width: '100%', display: 'flex', flexDirection: 'column', gap: 3}}>
            {error && <ErrorDialog error={error} onDismiss={() => setError(undefined)}/>}
            <BaseDialog
                title={cancelling && `Cancel the prompt to ${cancelling.handle ?? cancelling.accountId}?`}
                content={'If it is the one they are shown, they are told it was cancelled, and shown their next one.'
                    + (cancelling ? ownerNote(cancelling) : '')}
                dismissText="Keep it"
                acceptText="Cancel it"
                onAccept={() => {
                    if (cancelling) handleCancel(cancelling);
                    setCancelling(undefined);
                }}
                onDismiss={() => setCancelling(undefined)}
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
                        <QuestionAnswerRoundedIcon color="primary" sx={{fontSize: 32}}/>
                        <Typography variant="h4" component="h1" sx={{fontWeight: 700, letterSpacing: '-0.5px'}}>
                            Prompts
                        </Typography>
                    </Box>
                    <Typography variant="body2" color="text.secondary">
                        Yes/no questions the Confirm bot whispers to a player in the game. A player is shown one prompt
                        at a time, their oldest pending one, and again at each login until it is finished. They answer
                        by whispering back yes or no. A prompt is pending until they answer, it is cancelled or it
                        expires; a finished one is listed for a day. Services put prompts to players too, on the
                        service API: those are listed here as well, with the service that created them.
                    </Typography>
                </Box>
                <Button variant="outlined" size="small" startIcon={<RefreshRoundedIcon/>} onClick={load}>
                    Refresh
                </Button>
            </Box>

            {loadError && (
                <Alert severity="error" onClose={() => setLoadError(undefined)}>
                    Failed to load prompts: {loadError.text}
                </Alert>
            )}

            {/* New prompt */}
            <Card variant="outlined" sx={{p: 2}}>
                <Stack spacing={2}>
                    <Typography variant="h6">New prompt</Typography>
                    <PlayerPicker
                        label="Player"
                        onChange={setAccountId}
                        onlineOptions={onlinePlayers}
                        authHeader={authHeader}
                        sx={{maxWidth: 400}}
                    />
                    <TextField
                        label="Question"
                        value={text}
                        onChange={e => setText(e.target.value)}
                        placeholder="Will you play for team A tonight?"
                        error={textTooLong}
                        helperText={settings ? `${trimmed.length} of ${settings.maxTextLength} characters` : ''}
                        multiline
                        minRows={2}
                        fullWidth
                        size="small"
                    />
                    <Stack direction="row" spacing={1} alignItems="flex-start">
                        <TextField
                            label="Lifetime"
                            value={lifetime}
                            onChange={e => setLifetime(e.target.value)}
                            error={!!settings && !lifetimeValid}
                            helperText={settings
                                ? `From ${formatLifetime(settings.minLifetimeMinutes)} `
                                + `to ${formatLifetime(settings.maxLifetimeMinutes)}`
                                : ''}
                            type="number"
                            size="small"
                            slotProps={{htmlInput: {min: 0}}}
                            sx={{width: 200}}
                        />
                        <TextField
                            select
                            value={unitMinutes}
                            onChange={e => setUnitMinutes(Number(e.target.value))}
                            size="small"
                            sx={{width: 120}}
                        >
                            {UNITS.map(unit => (
                                <MenuItem key={unit.minutes} value={unit.minutes}>{unit.many}</MenuItem>
                            ))}
                        </TextField>
                    </Stack>
                    <Box>
                        <Button variant="contained" disabled={!canCreate} onClick={handleCreate}>Send prompt</Button>
                    </Box>
                </Stack>
            </Card>

            {/* Prompts */}
            <Card variant="outlined">
                {prompts === undefined
                    ? <Typography sx={{p: 2}} color="text.secondary">Loading...</Typography>
                    : prompts.length === 0
                        ? <Typography sx={{p: 2}} color="text.secondary">No prompts.</Typography>
                        : <TableContainer>
                            <Table size="small">
                                <TableHead>
                                    <TableRow>
                                        <TableCell>Player</TableCell>
                                        <TableCell>Question</TableCell>
                                        <TableCell>State</TableCell>
                                        <TableCell>Created</TableCell>
                                        <TableCell>Expires</TableCell>
                                        <TableCell/>
                                    </TableRow>
                                </TableHead>
                                <TableBody>
                                    {prompts.map(prompt => {
                                        const pending = prompt.state === ConfirmationPromptState.Pending;
                                        return (
                                            <TableRow key={prompt.id}>
                                                <TableCell>
                                                    <AccountLink accountId={prompt.accountId} handle={prompt.handle}/>
                                                    {pending && !online.has(prompt.accountId) && (
                                                        <Tooltip title="Shown the prompt at their next login">
                                                            <Typography variant="caption" color="warning.main"
                                                                        component="div">
                                                                offline
                                                            </Typography>
                                                        </Tooltip>
                                                    )}
                                                </TableCell>
                                                <TableCell sx={{maxWidth: 480}}>
                                                    <Typography variant="body2"
                                                                sx={{whiteSpace: 'pre-wrap', wordBreak: 'break-word'}}>
                                                        {prompt.text}
                                                    </Typography>
                                                </TableCell>
                                                <TableCell>
                                                    <Chip size="small" label={prompt.state}
                                                          color={STATE_COLORS[prompt.state]}/>
                                                    {prompt.finishedAt && (
                                                        <Tooltip title={formatDate(prompt.finishedAt)}>
                                                            <Typography variant="caption" color="text.secondary"
                                                                        component="div">
                                                                {formatRelativeTime(prompt.finishedAt)}
                                                            </Typography>
                                                        </Tooltip>
                                                    )}
                                                </TableCell>
                                                <TableCell>
                                                    <Tooltip title={formatDate(prompt.createdAt)}>
                                                        <Typography variant="body2">
                                                            {formatRelativeTime(prompt.createdAt)}
                                                        </Typography>
                                                    </Tooltip>
                                                    {prompt.createdByAccountId != null && (
                                                        <Typography variant="caption" color="text.secondary">
                                                            by <AccountLink accountId={prompt.createdByAccountId}
                                                                            handle={prompt.createdByHandle}/>
                                                        </Typography>
                                                    )}
                                                    {prompt.owner && (
                                                        <Typography variant="caption" color="text.secondary">
                                                            by the service{' '}
                                                            <Tooltip title={`Service token ${prompt.owner.id}`}>
                                                                <Link component={RouterLink} to="/service-tokens">
                                                                    {prompt.owner.name}
                                                                </Link>
                                                            </Tooltip>
                                                        </Typography>
                                                    )}
                                                </TableCell>
                                                <TableCell>
                                                    {pending && (
                                                        <Typography variant="body2">
                                                            {formatDate(prompt.expiresAt)}
                                                        </Typography>
                                                    )}
                                                </TableCell>
                                                <TableCell align="right">
                                                    {pending && (
                                                        <Button size="small" color="error"
                                                                disabled={busy === prompt.id}
                                                                onClick={() => setCancelling(prompt)}>
                                                            Cancel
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
