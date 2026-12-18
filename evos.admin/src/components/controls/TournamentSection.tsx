import React, {useCallback, useEffect, useState} from 'react';
import {Alert, Box, Button, Card, Chip, Collapse, Link, Stack, TextField, Tooltip, Typography} from '@mui/material';
import {Link as RouterLink, useNavigate} from 'react-router-dom';
import {useAuthHeader} from 'react-auth-kit';
import MilitaryTechRoundedIcon from '@mui/icons-material/MilitaryTechRounded';
import {
    createTournament,
    endTournament,
    formatDate,
    formatRelativeTime,
    getTournaments,
    renameTournament,
    Tournament,
    TOURNAMENT_MAX_NAME_LENGTH,
} from '../../lib/Evos';
import {EvosError, processError} from '../../lib/Error';
import BaseDialog from '../generic/BaseDialog';
import ErrorDialog from '../generic/ErrorDialog';
import SectionHeader, {FormToggle} from '../generic/SectionHeader';

// What the admin is told before ending the tournament
function endNote(tournament: Tournament): string {
    return 'The bot stops taking commands for it, and it is deleted.'
        + (tournament.owner
            ? ` The service ${tournament.owner.name} runs it: it is told the tournament ended, and its players' `
            + 'commands will not reach it any more.'
            : '');
}

// The name as typed, and why it will not do, if it will not
function useName(initial: string) {
    const [name, setName] = useState(initial);
    const trimmed = name.trim();
    const tooLong = trimmed.length > TOURNAMENT_MAX_NAME_LENGTH;
    return {name, setName, trimmed, tooLong, valid: !!trimmed && !tooLong};
}

// The tournament the Tournament chat bot takes players' commands for (TournamentController): one at a time, created
// by a service on the service API, or here by an admin to try the bot out
export default function TournamentSection({refresh}: { refresh: number }) {
    // Null when there is none
    const [tournament, setTournament] = useState<Tournament | null>();
    const [loadError, setLoadError] = useState<EvosError>();
    const [error, setError] = useState<EvosError>();
    const [busy, setBusy] = useState(false);
    const [ending, setEnding] = useState(false);
    const [formOpen, setFormOpen] = useState(false);
    // A new tournament's name, and the tournament's new name while the admin renames it
    const newName = useName('');
    const [renaming, setRenaming] = useState(false);
    const rename = useName('');

    const authHeader = useAuthHeader()();
    const navigate = useNavigate();

    const load = useCallback(() => {
        const abort = new AbortController();
        getTournaments(abort, authHeader)
            .then(resp => {
                setTournament(resp.data.tournaments[0] ?? null);
                setLoadError(undefined);
            })
            .catch(e => processError(e, setLoadError, navigate));
    }, [authHeader, navigate]);

    useEffect(() => load(), [load, refresh]);

    // A refusal reloads the tournament: what the page showed was likely stale
    const act = (request: Promise<{ data: Tournament }>, then: (tournament: Tournament) => void) => {
        setBusy(true);
        request
            .then(resp => then(resp.data))
            .catch(e => {
                processError(e, setError, navigate);
                load();
            })
            .finally(() => setBusy(false));
    };

    const handleCreate = () => {
        if (!newName.valid) return;
        act(createTournament(new AbortController(), authHeader, newName.trimmed), created => {
            setTournament(created);
            newName.setName('');
            setFormOpen(false);
        });
    };

    const handleRename = () => {
        if (!tournament || !rename.valid) return;
        act(renameTournament(new AbortController(), authHeader, tournament.id, rename.trimmed), renamed => {
            setTournament(renamed);
            setRenaming(false);
        });
    };

    const handleEnd = () => {
        if (!tournament) return;
        act(endTournament(new AbortController(), authHeader, tournament.id), () => {
            setTournament(null);
            setRenaming(false);
        });
    };

    const nameHelp = (name: { trimmed: string }) =>
        `${name.trimmed.length} of ${TOURNAMENT_MAX_NAME_LENGTH} characters`;

    return (
        <Box sx={{width: '100%'}}>
            {error && <ErrorDialog error={error} onDismiss={() => setError(undefined)}/>}
            <BaseDialog
                title={ending && tournament ? `End ${tournament.name}?` : undefined}
                content={tournament ? endNote(tournament) : undefined}
                dismissText="Keep it"
                acceptText="End it"
                onAccept={() => {
                    handleEnd();
                    setEnding(false);
                }}
                onDismiss={() => setEnding(false)}
            />

            <SectionHeader
                icon={<MilitaryTechRoundedIcon color="primary"/>}
                title="Tournament"
                action={tournament === null && (
                    <FormToggle label="New tournament" open={formOpen} onToggle={() => setFormOpen(open => !open)}/>
                )}
            />

            {loadError && (
                <Alert severity="error" onClose={() => setLoadError(undefined)} sx={{mb: 2}}>
                    Failed to load the tournament: {loadError.text}
                </Alert>
            )}

            {/* New tournament */}
            <Collapse in={formOpen && tournament === null}>
                <Card variant="outlined" sx={{p: 2, mb: 2}}>
                    <Stack spacing={2}>
                        <Alert severity="info">
                            A tournament created here is for trying the bot out: the lobby takes every command itself
                            and sends it nowhere, so players are told it is done. Services create tournaments for
                            players on the service API.
                        </Alert>
                        <TextField
                            label="Name"
                            value={newName.name}
                            onChange={e => newName.setName(e.target.value)}
                            placeholder="Spring Cup"
                            error={newName.tooLong}
                            helperText={nameHelp(newName)}
                            size="small"
                            sx={{maxWidth: 400}}
                        />
                        <Box>
                            <Button variant="contained" disabled={!newName.valid || busy} onClick={handleCreate}>
                                Create a tournament to try out
                            </Button>
                        </Box>
                    </Stack>
                </Card>
            </Collapse>

            {tournament === undefined
                ? (
                    <Card variant="outlined">
                        <Typography sx={{p: 2}} color="text.secondary">Loading...</Typography>
                    </Card>
                )
                : tournament === null
                    ? (
                        <Card variant="outlined">
                            <Typography sx={{p: 2}} color="text.secondary">No tournament is running.</Typography>
                        </Card>
                    )
                    : (
                        /* The tournament */
                        <Card variant="outlined" sx={{p: 2}}>
                            <Stack spacing={2}>
                                <Box sx={{display: 'flex', alignItems: 'center', gap: 1}}>
                                    <Typography variant="h6">{tournament.name}</Typography>
                                    {!tournament.owner && <Chip size="small" label="Tryout"/>}
                                </Box>
                                <Typography variant="body2" color="text.secondary">
                                    Created{' '}
                                    <Tooltip title={formatDate(tournament.createdAt)}>
                                        <span>{formatRelativeTime(tournament.createdAt)}</span>
                                    </Tooltip>
                                    {tournament.owner && (
                                        <>
                                            {' '}by the service{' '}
                                            <Tooltip title={`Service token ${tournament.owner.id}`}>
                                                <Link component={RouterLink} to="/service-tokens">
                                                    {tournament.owner.name}
                                                </Link>
                                            </Tooltip>
                                            , which takes players' commands for it.
                                        </>
                                    )}
                                    {tournament.createdByAccountId != null && (
                                        <>
                                            {' '}by{' '}
                                            <Link component={RouterLink}
                                                  to={`/account/${tournament.createdByAccountId}`}>
                                                {tournament.createdByHandle ?? tournament.createdByAccountId}
                                            </Link>
                                            , to try the bot out: the lobby takes its commands itself.
                                        </>
                                    )}
                                </Typography>
                                {renaming
                                    ? (
                                        <Stack direction="row" spacing={1} alignItems="flex-start">
                                            <TextField
                                                label="New name"
                                                value={rename.name}
                                                onChange={e => rename.setName(e.target.value)}
                                                error={rename.tooLong}
                                                helperText={nameHelp(rename)}
                                                size="small"
                                                sx={{width: 400}}
                                                autoFocus
                                            />
                                            <Button variant="contained" disabled={!rename.valid || busy}
                                                    onClick={handleRename}>
                                                Rename
                                            </Button>
                                            <Button onClick={() => setRenaming(false)}>Cancel</Button>
                                        </Stack>
                                    )
                                    : (
                                        <Stack direction="row" spacing={1}>
                                            <Button variant="outlined" disabled={busy}
                                                    onClick={() => {
                                                        rename.setName(tournament.name);
                                                        setRenaming(true);
                                                    }}>
                                                Rename
                                            </Button>
                                            <Button variant="outlined" color="error" disabled={busy}
                                                    onClick={() => setEnding(true)}>
                                                End
                                            </Button>
                                        </Stack>
                                    )}
                            </Stack>
                        </Card>
                    )}
        </Box>
    );
}
