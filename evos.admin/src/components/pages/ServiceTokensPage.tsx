import React, {useCallback, useEffect, useState} from 'react';
import {
    Alert,
    Box,
    Button,
    Card,
    Checkbox,
    Chip,
    Dialog,
    DialogActions,
    DialogContent,
    DialogContentText,
    DialogTitle,
    FormControlLabel,
    Link,
    Stack,
    Switch,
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
import KeyRoundedIcon from '@mui/icons-material/KeyRounded';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded';
import {
    CreatedServiceToken,
    createServiceToken,
    formatDate,
    formatRelativeTime,
    getServiceTokens,
    revokeServiceToken,
    ServiceToken,
    ServiceTokenStatus,
    setServiceTokenWebhook,
} from '../../lib/Evos';
import {EvosError, processError} from '../../lib/Error';
import {copyToClipboard} from '../../lib/Lib';
import BaseDialog from '../generic/BaseDialog';
import ErrorDialog from '../generic/ErrorDialog';

const STATUS_COLORS: Record<ServiceTokenStatus, 'success' | 'default' | 'error'> = {
    [ServiceTokenStatus.Active]: 'success',
    [ServiceTokenStatus.Expired]: 'default',
    [ServiceTokenStatus.Revoked]: 'error',
};

// What each scope opens; one not listed here is shown by its name alone
const SCOPE_DESCRIPTIONS: Record<string, string> = {
    LobbyStatus: "The lobby's status: the players online, the queues, the game servers and the games",
    Players: 'Players looked up by handle or account id',
    Events: 'Match events: creating them, and running the ones it created',
    Prompts: 'Confirmation prompts: asking players yes/no questions, and following the ones it asked',
    MapPickBan: 'Map pick/ban sessions: starting them for two captains, and following the ones it started',
    Tournament: "The tournament the Tournament bot takes players' commands for, which it sends to the token's "
        + 'webhook: creating one, and following its own',
};

// The scopes a scope brings with it, which the form ticks and locks while it is picked. Events, Prompts and MapPickBan
// bring Players: their answers show the players' handles, and creating an event, a prompt or a session tells which
// account ids exist, so a token with any of them looks players up anyway. Tournament brings them all: a tournament's
// service runs its matches, asks its players and has its maps picked. Only this form does it: the server takes the
// scopes it is sent.
const IMPLIED_SCOPES: Record<string, string[]> = {
    Events: ['Players'],
    Prompts: ['Players'],
    MapPickBan: ['Players'],
    Tournament: ['Players', 'Events', 'Prompts', 'MapPickBan'],
};

function AdminLink({accountId, handle}: { accountId?: number, handle?: string }) {
    return accountId == null
        ? null
        : <Link component={RouterLink} to={`/account/${accountId}`}>{handle ?? accountId}</Link>;
}

// A value shown this once, read only, with a button that copies it
function ShownOnce({label, value, minRows}: { label: string, value: string, minRows: number }) {
    const [copied, setCopied] = useState(false);
    return (
        <Box sx={{mt: 2}}>
            <TextField
                label={label}
                value={value}
                fullWidth
                multiline
                minRows={minRows}
                onFocus={e => e.target.select()}
                slotProps={{input: {readOnly: true, sx: {fontFamily: 'monospace', fontSize: 12}}}}
            />
            <Button
                size="small"
                startIcon={<ContentCopyRoundedIcon/>}
                onClick={() => copyToClipboard(value).then(setCopied)}
                sx={{mt: 0.5}}
            >
                {copied ? 'Copied' : 'Copy'}
            </Button>
        </Box>
    );
}

// Sets, changes or clears a token's webhook URL. A URL comes with a new webhook secret, which the dialog then shows
// once, closable only by Done, as a new token's JWT.
function WebhookDialog({token, onSet, onRefused, onClose}: {
    token: ServiceToken,
    // With the token as the server has it after the change
    onSet: (token: ServiceToken) => void,
    onRefused: (e: unknown) => void,
    onClose: () => void,
}) {
    const [url, setUrl] = useState(token.webhookUrl ?? '');
    const [busy, setBusy] = useState(false);
    // The new secret, shown this once
    const [secret, setSecret] = useState<string>();

    const authHeader = useAuthHeader()();

    const clearing = url.trim() === '';
    const canSave = !busy && (!clearing || !!token.webhookUrl);

    const handleSave = () => {
        if (!canSave) return;
        setBusy(true);
        setServiceTokenWebhook(new AbortController(), authHeader, token.id, clearing ? undefined : url.trim())
            .then(resp => {
                onSet(resp.data.token);
                if (resp.data.webhookSecret) {
                    setSecret(resp.data.webhookSecret);
                } else {
                    onClose();
                }
            })
            .catch(onRefused)
            .finally(() => setBusy(false));
    };

    return (
        // Once the secret is shown, no closing by a click outside: it would be lost
        <Dialog open fullWidth maxWidth="sm" onClose={secret || busy ? undefined : onClose}>
            {secret === undefined
                ? <>
                    <DialogTitle>Webhook of {token.name}</DialogTitle>
                    <DialogContent>
                        <DialogContentText>
                            Where the lobby sends this token's webhooks: an https URL, or http to this machine
                            (localhost or a loopback IP address). Saving a URL, even the same one, gives the token a new
                            webhook secret: the receiver needs it to verify webhooks from then on, the ones still being
                            retried included. An empty URL clears the webhook.
                        </DialogContentText>
                        <TextField
                            label="Webhook URL"
                            value={url}
                            onChange={e => setUrl(e.target.value)}
                            onKeyDown={e => e.key === 'Enter' && handleSave()}
                            fullWidth
                            autoFocus
                            size="small"
                            sx={{mt: 2}}
                        />
                    </DialogContent>
                    <DialogActions>
                        <Button disabled={busy} onClick={onClose}>Cancel</Button>
                        <Button variant="contained" disabled={!canSave} onClick={handleSave}>
                            {clearing ? 'Clear' : 'Save'}
                        </Button>
                    </DialogActions>
                </>
                : <>
                    <DialogTitle>New webhook secret of {token.name}</DialogTitle>
                    <DialogContent>
                        <DialogContentText>
                            Give it to the receiver now: it is not shown again. The token's webhooks are signed with
                            it from now on, the ones still being retried included.
                        </DialogContentText>
                        <ShownOnce label="Webhook secret" value={secret} minRows={1}/>
                    </DialogContent>
                    <DialogActions>
                        <Button variant="contained" onClick={onClose}>Done</Button>
                    </DialogActions>
                </>
            }
        </Dialog>
    );
}

// Service tokens: what external software, such as a tournament's, uses on the service API (ServiceTokenController)
export default function ServiceTokensPage() {
    const [tokens, setTokens] = useState<ServiceToken[]>();
    const [scopes, setScopes] = useState<string[]>([]);
    const [maxLifetimeDays, setMaxLifetimeDays] = useState<number>();
    const [loadError, setLoadError] = useState<EvosError>();
    const [error, setError] = useState<EvosError>();
    // The token being revoked, or 'new' while one is created
    const [busy, setBusy] = useState<string>();

    const [name, setName] = useState('');
    const [description, setDescription] = useState('');
    const [picked, setPicked] = useState<string[]>([]);
    const [renewable, setRenewable] = useState(false);
    const [lifetime, setLifetime] = useState('');
    const [webhookUrl, setWebhookUrl] = useState('');

    // The token just created, whose JWT and webhook secret are shown this once
    const [created, setCreated] = useState<CreatedServiceToken>();
    const [revoking, setRevoking] = useState<ServiceToken>();
    // The token whose webhook is being set
    const [webhookOf, setWebhookOf] = useState<ServiceToken>();

    const authHeader = useAuthHeader()();
    const navigate = useNavigate();

    const load = useCallback(() => {
        const abort = new AbortController();
        getServiceTokens(abort, authHeader)
            .then(resp => {
                setTokens(resp.data.tokens);
                setScopes(resp.data.scopes);
                setMaxLifetimeDays(resp.data.maxLifetimeDays);
                setLoadError(undefined);
            })
            .catch(e => processError(e, setLoadError, navigate));
        return () => abort.abort();
    }, [authHeader, navigate]);

    useEffect(load, [load]);

    const lifetimeDays = lifetime.trim() === '' ? undefined : Number(lifetime);
    const lifetimeValid = lifetimeDays === undefined
        || (Number.isInteger(lifetimeDays) && lifetimeDays >= 1 && (!maxLifetimeDays || lifetimeDays <= maxLifetimeDays));
    const canCreate = !!name.trim() && picked.length > 0 && lifetimeValid && busy !== 'new';

    const togglePicked = (scope: string, on: boolean) =>
        setPicked(prev => on ? [...prev.filter(s => s !== scope), scope] : prev.filter(s => s !== scope));

    // The picked scopes that bring this one with them (IMPLIED_SCOPES); picked stays what the admin ticked, so
    // unticking Events leaves Players as the admin had it
    const impliedBy = (scope: string) => picked.filter(p => IMPLIED_SCOPES[p]?.includes(scope));
    const isPicked = (scope: string) => picked.includes(scope) || impliedBy(scope).length > 0;

    const handleCreate = () => {
        if (!canCreate) return;
        setBusy('new');
        createServiceToken(new AbortController(), authHeader, {
            name: name.trim(),
            description: description.trim() || undefined,
            scopes: scopes.filter(isPicked),
            renewable,
            lifetimeDays,
            webhookUrl: webhookUrl.trim() || undefined,
        })
            .then(resp => {
                setTokens(prev => [resp.data.token, ...(prev ?? [])]);
                setCreated(resp.data);
                setName('');
                setDescription('');
                setPicked([]);
                setRenewable(false);
                setLifetime('');
                setWebhookUrl('');
            })
            .catch(e => processError(e, setError, navigate))
            .finally(() => setBusy(undefined));
    };

    // The token as the server has it after a change
    const replaceToken = (token: ServiceToken) => setTokens(prev => prev?.map(t => t.id === token.id ? token : t));

    // A refusal reloads the list: it was likely stale
    const handleRefusal = (e: unknown) => {
        processError(e, setError, navigate);
        load();
    };

    const handleRevoke = (token: ServiceToken) => {
        setBusy(token.id);
        revokeServiceToken(new AbortController(), authHeader, token.id)
            .then(resp => replaceToken(resp.data))
            .catch(handleRefusal)
            .finally(() => setBusy(undefined));
    };

    return (
        <Box sx={{width: '100%', display: 'flex', flexDirection: 'column', gap: 3}}>
            {error && <ErrorDialog error={error} onDismiss={() => setError(undefined)}/>}
            <BaseDialog
                title={revoking && `Revoke ${revoking.name}?`}
                content="Every request made with it is refused at once. This cannot be undone."
                acceptText="Revoke"
                onAccept={() => {
                    if (revoking) handleRevoke(revoking);
                    setRevoking(undefined);
                }}
                onDismiss={() => setRevoking(undefined)}
            />
            {webhookOf && (
                <WebhookDialog
                    key={webhookOf.id}
                    token={webhookOf}
                    onSet={replaceToken}
                    onRefused={handleRefusal}
                    onClose={() => setWebhookOf(undefined)}
                />
            )}
            {/* No closing by a click outside: the JWT would be lost */}
            <Dialog open={!!created} fullWidth maxWidth="sm">
                <DialogTitle>{created?.token.name} created</DialogTitle>
                <DialogContent>
                    <DialogContentText>
                        Copy its JWT now: it is not shown again. The service sends it in each request
                        as <code>Authorization: Bearer &lt;JWT&gt;</code>.
                    </DialogContentText>
                    <ShownOnce label="JWT" value={created?.jwt ?? ''} minRows={4}/>
                    {created?.webhookSecret && (
                        <>
                            <DialogContentText sx={{mt: 3}}>
                                Give its webhook secret to the receiver now: it is not shown again either. The
                                receiver verifies the token's webhooks with it.
                            </DialogContentText>
                            <ShownOnce label="Webhook secret" value={created.webhookSecret} minRows={1}/>
                        </>
                    )}
                </DialogContent>
                <DialogActions>
                    <Button variant="contained" onClick={() => setCreated(undefined)}>Done</Button>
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
                        <KeyRoundedIcon color="primary" sx={{fontSize: 32}}/>
                        <Typography variant="h4" component="h1" sx={{fontWeight: 700, letterSpacing: '-0.5px'}}>
                            Service Tokens
                        </Typography>
                    </Box>
                    <Typography variant="body2" color="text.secondary">
                        Tokens for external software, such as a tournament's, on the service API. A token opens the
                        routes of its scopes, and one with a webhook URL gets the lobby's webhooks there. Its reference
                        is at <code>/scalar/v1</code> on the service API's port.
                    </Typography>
                </Box>
                <Button variant="outlined" size="small" startIcon={<RefreshRoundedIcon/>} onClick={load}>
                    Refresh
                </Button>
            </Box>

            {loadError && (
                <Alert severity="error" onClose={() => setLoadError(undefined)}>
                    Failed to load service tokens: {loadError.text}
                </Alert>
            )}

            {/* New token */}
            <Card variant="outlined" sx={{p: 2}}>
                <Stack spacing={2}>
                    <Typography variant="h6">New token</Typography>
                    <Stack direction={{xs: 'column', md: 'row'}} spacing={2}>
                        <TextField
                            label="Name"
                            value={name}
                            onChange={e => setName(e.target.value)}
                            size="small"
                            sx={{flex: 1}}
                        />
                        <TextField
                            label="Description (optional)"
                            value={description}
                            onChange={e => setDescription(e.target.value)}
                            size="small"
                            sx={{flex: 2}}
                        />
                        <TextField
                            label="Lifetime in days"
                            value={lifetime}
                            onChange={e => setLifetime(e.target.value)}
                            placeholder={maxLifetimeDays ? `${maxLifetimeDays}` : ''}
                            error={!lifetimeValid}
                            helperText={maxLifetimeDays ? `1 to ${maxLifetimeDays}; empty for ${maxLifetimeDays}` : ''}
                            type="number"
                            size="small"
                            slotProps={{htmlInput: {min: 1, max: maxLifetimeDays}}}
                            sx={{width: 200}}
                        />
                    </Stack>
                    <Box>
                        <Typography variant="subtitle2">Scopes</Typography>
                        <Stack>
                            {scopes.map(scope => {
                                const by = impliedBy(scope);
                                return (
                                    <FormControlLabel
                                        key={scope}
                                        disabled={by.length > 0}
                                        control={<Checkbox
                                            size="small"
                                            checked={isPicked(scope)}
                                            onChange={e => togglePicked(scope, e.target.checked)}
                                        />}
                                        label={
                                            <Typography variant="body2">
                                                {scope}
                                                {SCOPE_DESCRIPTIONS[scope] && (
                                                    <Typography component="span" variant="body2" color="text.secondary">
                                                        {' '}— {SCOPE_DESCRIPTIONS[scope]}
                                                    </Typography>
                                                )}
                                                {by.length > 0 && (
                                                    <Typography component="span" variant="body2" color="text.secondary">
                                                        {' '}(comes with {by.join(', ')})
                                                    </Typography>
                                                )}
                                            </Typography>
                                        }
                                    />
                                );
                            })}
                        </Stack>
                    </Box>
                    <Box>
                        <FormControlLabel
                            control={<Switch checked={renewable} onChange={e => setRenewable(e.target.checked)}/>}
                            label="Renewable"
                        />
                        <Typography variant="caption" color="text.secondary" component="div">
                            A renewable token can renew itself on the service API: it gets a new JWT, valid for its
                            lifetime from then on, and every JWT it had stops working.
                        </Typography>
                    </Box>
                    <TextField
                        label="Webhook URL (optional)"
                        value={webhookUrl}
                        onChange={e => setWebhookUrl(e.target.value)}
                        helperText={"Where the lobby sends the token's webhooks: https, or http to this machine " +
                            "(localhost or a loopback IP address). The receiver verifies them with the webhook " +
                            "secret, shown once with the JWT."}
                        size="small"
                        fullWidth
                    />
                    <Box>
                        <Button variant="contained" disabled={!canCreate} onClick={handleCreate}>Create token</Button>
                    </Box>
                </Stack>
            </Card>

            {/* Tokens */}
            <Card variant="outlined">
                {tokens === undefined
                    ? <Typography sx={{p: 2}} color="text.secondary">Loading...</Typography>
                    : tokens.length === 0
                        ? <Typography sx={{p: 2}} color="text.secondary">No tokens.</Typography>
                        : <TableContainer>
                            <Table size="small">
                                <TableHead>
                                    <TableRow>
                                        <TableCell>Token</TableCell>
                                        <TableCell>Scopes</TableCell>
                                        <TableCell>Webhook</TableCell>
                                        <TableCell>Status</TableCell>
                                        <TableCell>Created</TableCell>
                                        <TableCell>Expires</TableCell>
                                        <TableCell/>
                                    </TableRow>
                                </TableHead>
                                <TableBody>
                                    {tokens.map(token => (
                                        <TableRow key={token.id}>
                                            <TableCell>
                                                <Typography variant="body2" sx={{fontWeight: 600}}>{token.name}</Typography>
                                                {token.description && (
                                                    <Typography variant="caption" color="text.secondary">
                                                        {token.description}
                                                    </Typography>
                                                )}
                                            </TableCell>
                                            <TableCell>
                                                <Stack direction="row" spacing={0.5} flexWrap="wrap" useFlexGap>
                                                    {token.scopes.map(scope => (
                                                        <Tooltip key={scope} title={SCOPE_DESCRIPTIONS[scope] ?? ''}>
                                                            <Chip size="small" variant="outlined" label={scope}/>
                                                        </Tooltip>
                                                    ))}
                                                </Stack>
                                            </TableCell>
                                            <TableCell sx={{maxWidth: 280}}>
                                                {token.webhookUrl
                                                    ? <Typography variant="body2" sx={{wordBreak: 'break-all'}}>
                                                        {token.webhookUrl}
                                                    </Typography>
                                                    : <Typography variant="body2" color="text.secondary">None</Typography>
                                                }
                                            </TableCell>
                                            <TableCell>
                                                <Chip size="small" label={token.status} color={STATUS_COLORS[token.status]}/>
                                                {token.revokedAt && (
                                                    <Typography variant="caption" color="text.secondary" component="div">
                                                        {formatRelativeTime(token.revokedAt)}
                                                        {token.revokedByAccountId != null && (
                                                            <> by <AdminLink accountId={token.revokedByAccountId}
                                                                             handle={token.revokedByHandle}/></>
                                                        )}
                                                    </Typography>
                                                )}
                                            </TableCell>
                                            <TableCell>
                                                <Tooltip title={formatDate(token.createdAt)}>
                                                    <Typography variant="body2">{formatRelativeTime(token.createdAt)}</Typography>
                                                </Tooltip>
                                                <Typography variant="caption" color="text.secondary">
                                                    by <AdminLink accountId={token.createdByAccountId} handle={token.createdByHandle}/>
                                                </Typography>
                                            </TableCell>
                                            <TableCell>
                                                <Typography variant="body2">{formatDate(token.expiresAt)}</Typography>
                                                <Typography variant="caption" color="text.secondary" component="div">
                                                    {token.lifetimeDays} days{token.renewable ? ', renewable' : ''}
                                                    {token.renewedAt && `, renewed ${formatRelativeTime(token.renewedAt)}`}
                                                </Typography>
                                            </TableCell>
                                            <TableCell align="right">
                                                {token.status === ServiceTokenStatus.Active && (
                                                    <Stack direction="row" spacing={1} justifyContent="flex-end">
                                                        <Button size="small" disabled={busy === token.id}
                                                                onClick={() => setWebhookOf(token)}>
                                                            Webhook
                                                        </Button>
                                                        <Button size="small" color="error" disabled={busy === token.id}
                                                                onClick={() => setRevoking(token)}>
                                                            Revoke
                                                        </Button>
                                                    </Stack>
                                                )}
                                            </TableCell>
                                        </TableRow>
                                    ))}
                                </TableBody>
                            </Table>
                        </TableContainer>
                }
            </Card>
        </Box>
    );
}
