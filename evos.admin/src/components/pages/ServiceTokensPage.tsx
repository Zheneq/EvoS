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
};

function AdminLink({accountId, handle}: { accountId?: number, handle?: string }) {
    return accountId == null
        ? null
        : <Link component={RouterLink} to={`/account/${accountId}`}>{handle ?? accountId}</Link>;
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

    // The token just created, whose JWT is shown this once
    const [created, setCreated] = useState<CreatedServiceToken>();
    const [copied, setCopied] = useState(false);
    const [revoking, setRevoking] = useState<ServiceToken>();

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

    const handleCreate = () => {
        if (!canCreate) return;
        setBusy('new');
        createServiceToken(new AbortController(), authHeader, {
            name: name.trim(),
            description: description.trim() || undefined,
            scopes: scopes.filter(scope => picked.includes(scope)),
            renewable,
            lifetimeDays,
        })
            .then(resp => {
                setTokens(prev => [resp.data.token, ...(prev ?? [])]);
                setCopied(false);
                setCreated(resp.data);
                setName('');
                setDescription('');
                setPicked([]);
                setRenewable(false);
                setLifetime('');
            })
            .catch(e => processError(e, setError, navigate))
            .finally(() => setBusy(undefined));
    };

    // The token as the server has it after the revocation. A refusal reloads the list: it was likely stale.
    const handleRevoke = (token: ServiceToken) => {
        setBusy(token.id);
        revokeServiceToken(new AbortController(), authHeader, token.id)
            .then(resp => setTokens(prev => prev?.map(t => t.id === resp.data.id ? resp.data : t)))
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
                title={revoking && `Revoke ${revoking.name}?`}
                content="Every request made with it is refused at once. This cannot be undone."
                acceptText="Revoke"
                onAccept={() => {
                    if (revoking) handleRevoke(revoking);
                    setRevoking(undefined);
                }}
                onDismiss={() => setRevoking(undefined)}
            />
            {/* No closing by a click outside: the JWT would be lost */}
            <Dialog open={!!created} fullWidth maxWidth="sm">
                <DialogTitle>{created?.token.name} created</DialogTitle>
                <DialogContent>
                    <DialogContentText>
                        Copy its JWT now: it is not shown again. The service sends it in each request
                        as <code>Authorization: Bearer &lt;JWT&gt;</code>.
                    </DialogContentText>
                    <TextField
                        value={created?.jwt ?? ''}
                        fullWidth
                        multiline
                        minRows={4}
                        onFocus={e => e.target.select()}
                        slotProps={{input: {readOnly: true, sx: {fontFamily: 'monospace', fontSize: 12}}}}
                        sx={{mt: 2}}
                    />
                </DialogContent>
                <DialogActions>
                    <Button
                        startIcon={<ContentCopyRoundedIcon/>}
                        onClick={() => created && copyToClipboard(created.jwt).then(setCopied)}
                    >
                        {copied ? 'Copied' : 'Copy'}
                    </Button>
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
                        routes of its scopes. Its reference is at <code>/scalar/v1</code> on the service API's port.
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
                            {scopes.map(scope => (
                                <FormControlLabel
                                    key={scope}
                                    control={<Checkbox
                                        size="small"
                                        checked={picked.includes(scope)}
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
                                        </Typography>
                                    }
                                />
                            ))}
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
                                                    <Button size="small" color="error" disabled={busy === token.id}
                                                            onClick={() => setRevoking(token)}>
                                                        Revoke
                                                    </Button>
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
