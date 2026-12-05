import React, {useEffect, useState} from "react";
import {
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
    LinearProgress,
    Stack,
    Table,
    TableBody,
    TableCell,
    TableHead,
    TableRow,
    TextField,
    Typography
} from "@mui/material";
import DoNotDisturbOnRoundedIcon from "@mui/icons-material/DoNotDisturbOnRounded";
import {useAuthHeader} from "react-auth-kit";
import {useNavigate} from "react-router-dom";
import {
    addGameTypeBlock,
    DisableFlags,
    editGameTypeBlock,
    GameTypeBlock,
    getGameTypeBlocks,
    liftGameTypeBlock
} from "../../lib/Evos";
import {EvosError, processError} from "../../lib/Error";
import BaseDialog from "../generic/BaseDialog";
import ErrorDialog from "../generic/ErrorDialog";

interface GameTypeBlocksProps {
    accountId: number;
    handle: string;
}

const FLAGS: [DisableFlags, string, string][] = [
    [DisableFlags.Games, "Games", "queue, ready up, create or join any game"],
    [DisableFlags.GroupManagement, "Group Management", "invite, join, leave, kick, promote"],
];

const DEFAULT_SOURCE = "Admin";

function flagLabels(flags: number): string[] {
    return FLAGS.filter(([flag]) => (flags & flag) !== 0).map(([, label]) => label);
}

function FlagCheckboxes({flags, onChange}: { flags: number, onChange: (flags: number) => void }) {
    return (
        <Stack>
            {FLAGS.map(([flag, label, description]) => (
                <FormControlLabel
                    key={flag}
                    control={<Checkbox checked={(flags & flag) !== 0} onChange={() => onChange(flags ^ flag)}/>}
                    label={<>
                        {label}{" "}
                        <Typography component="span" variant="caption" color="text.secondary">({description})</Typography>
                    </>}
                />
            ))}
        </Stack>
    );
}

// A player's blocks: events set them before a match, and an admin can add, edit or lift one if something goes wrong.
// Adding never replaces a block and editing never re-creates a lifted one: the server refuses, and the list is reloaded.
export default function GameTypeBlocks({accountId, handle}: GameTypeBlocksProps) {
    const [blocks, setBlocks] = useState<GameTypeBlock[]>();
    const [updateTs, setUpdateTs] = useState(new Date());
    const [processing, setProcessing] = useState(false);
    const [error, setError] = useState<EvosError>();

    const [source, setSource] = useState(DEFAULT_SOURCE);
    const [reason, setReason] = useState("");
    const [flags, setFlags] = useState<number>(DisableFlags.Games);

    // The listed block being edited, with the new reason and flags
    const [editing, setEditing] = useState<GameTypeBlock>();
    // The listed block the admin is asked to confirm lifting
    const [lifting, setLifting] = useState<GameTypeBlock>();

    const authHeader = useAuthHeader()();
    const navigate = useNavigate();

    useEffect(() => {
        if (!accountId) return;
        const abort = new AbortController();
        getGameTypeBlocks(abort, authHeader, accountId)
            .then(resp => setBlocks(resp.data.blocks))
            .catch(e => processError(e, setError, navigate));
        return () => abort.abort();
    }, [authHeader, navigate, accountId, updateTs]);

    // The list is reloaded either way: a refused change means it was stale
    const run = (action: (abort: AbortController) => Promise<unknown>, onSuccess?: () => void) => {
        setProcessing(true);
        action(new AbortController())
            .then(() => onSuccess?.())
            .catch(e => processError(e, setError, navigate))
            .finally(() => {
                setProcessing(false);
                setUpdateTs(new Date());
            });
    };

    const handleAdd = (event: React.FormEvent) => {
        event.preventDefault();
        const block: GameTypeBlock = {source: source.trim(), reason: reason.trim(), flags};
        if (!block.source || !block.reason || !block.flags) return;
        run(abort => addGameTypeBlock(abort, authHeader, accountId, block), () => setReason(""));
    };

    const handleEditSave = () => {
        if (!editing) return;
        const block: GameTypeBlock = {...editing, reason: editing.reason.trim()};
        setEditing(undefined);
        run(abort => editGameTypeBlock(abort, authHeader, accountId, block));
    };

    const handleLiftConfirm = () => {
        if (!lifting) return;
        const liftedSource = lifting.source;
        setLifting(undefined);
        run(abort => liftGameTypeBlock(abort, authHeader, accountId, liftedSource));
    };

    return (
        <Card variant="outlined">
            {error && <ErrorDialog error={error} onDismiss={() => setError(undefined)}/>}

            <BaseDialog
                title={lifting ? `Lift block from ${lifting.source}?` : undefined}
                content={lifting && `${handle} will no longer be blocked from ${flagLabels(lifting.flags).join(" and ")} `
                    + `by "${lifting.reason}".`}
                onDismiss={() => setLifting(undefined)}
                onAccept={handleLiftConfirm}
                acceptText="Lift Block"
            />

            <Dialog open={!!editing} onClose={() => setEditing(undefined)} fullWidth maxWidth="sm">
                <DialogTitle>{`Edit block from ${editing?.source}`}</DialogTitle>
                <DialogContent>
                    <DialogContentText sx={{mb: 1}}>
                        {`This changes the block ${handle} already has from ${editing?.source}. `
                            + `If an event set it, the event still lifts it when it is done.`}
                    </DialogContentText>
                    <TextField
                        margin="dense"
                        size="small"
                        required
                        fullWidth
                        label="Reason (shown to the player)"
                        value={editing?.reason ?? ""}
                        onChange={e => editing && setEditing({...editing, reason: e.target.value})}
                    />
                    <FlagCheckboxes
                        flags={editing?.flags ?? 0}
                        onChange={newFlags => editing && setEditing({...editing, flags: newFlags})}
                    />
                </DialogContent>
                <DialogActions>
                    <Button onClick={handleEditSave} disabled={!editing?.reason.trim() || !editing?.flags}>Save</Button>
                    <Button onClick={() => setEditing(undefined)}>Cancel</Button>
                </DialogActions>
            </Dialog>

            <Stack spacing={2} sx={{width: '100%'}}>
                <Box sx={{display: 'flex', alignItems: 'center', gap: 1}}>
                    <DoNotDisturbOnRoundedIcon color={blocks?.length ? "warning" : "primary"}/>
                    <Typography variant="h6" sx={{fontWeight: 600}}>Blocks</Typography>
                </Box>

                {blocks === undefined && <LinearProgress sx={{borderRadius: 1}}/>}
                {blocks?.length === 0 && (
                    <Typography variant="body2" color="text.secondary">No active blocks</Typography>
                )}
                {!!blocks?.length && (
                    <Table size="small">
                        <TableHead>
                            <TableRow>
                                <TableCell>Source</TableCell>
                                <TableCell>Reason</TableCell>
                                <TableCell>Blocked from</TableCell>
                                <TableCell/>
                            </TableRow>
                        </TableHead>
                        <TableBody>
                            {blocks.map(block => (
                                <TableRow key={block.source}>
                                    <TableCell><Chip label={block.source} size="small"/></TableCell>
                                    <TableCell>{block.reason}</TableCell>
                                    <TableCell>
                                        <Stack direction="row" spacing={0.5} useFlexGap flexWrap="wrap">
                                            {flagLabels(block.flags).map(label => <Chip key={label} label={label} size="small"/>)}
                                        </Stack>
                                    </TableCell>
                                    <TableCell align="right" sx={{whiteSpace: 'nowrap'}}>
                                        <Button size="small" disabled={processing} onClick={() => setEditing(block)}>
                                            Edit
                                        </Button>
                                        <Button size="small" color="warning" disabled={processing} onClick={() => setLifting(block)}>
                                            Lift
                                        </Button>
                                    </TableCell>
                                </TableRow>
                            ))}
                        </TableBody>
                    </Table>
                )}

                <Box component="form" onSubmit={handleAdd} noValidate sx={{display: 'flex', flexDirection: 'column', gap: 1}}>
                    <Typography variant="subtitle2">Add Block</Typography>
                    <TextField
                        size="small"
                        required
                        fullWidth
                        label="Source"
                        helperText="One block per source; edit a listed block to change it"
                        value={source}
                        onChange={e => setSource(e.target.value)}
                    />
                    <TextField
                        size="small"
                        required
                        fullWidth
                        label="Reason (shown to the player)"
                        value={reason}
                        onChange={e => setReason(e.target.value)}
                    />
                    <FlagCheckboxes flags={flags} onChange={setFlags}/>
                    <Button
                        type="submit"
                        fullWidth
                        variant="contained"
                        color="warning"
                        startIcon={<DoNotDisturbOnRoundedIcon/>}
                        disabled={!accountId || processing || !source.trim() || !reason.trim() || !flags}
                    >
                        {`Block ${handle}`}
                    </Button>
                    {processing && <LinearProgress sx={{borderRadius: 1}}/>}
                </Box>
            </Stack>
        </Card>
    );
}
