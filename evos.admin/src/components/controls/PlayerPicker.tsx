import React, {useEffect, useRef, useState} from 'react';
import {Autocomplete, SxProps, TextField} from '@mui/material';
import {findPlayers, PlayerData} from '../../lib/Evos';

interface PlayerPickerProps {
    label: string;
    // The player picked: one chosen from the list, or the account id typed in; undefined for none
    onChange: (accountId?: number) => void;
    // Offered before anything is typed
    onlineOptions: PlayerData[];
    authHeader: string;
    size?: 'small' | 'medium';
    sx?: SxProps;
}

const SEARCH_DELAY_MS = 300;

function mergeUnique(a: PlayerData[], b: PlayerData[]): PlayerData[] {
    const seen = new Set<number>();
    return [...a, ...b].filter(p => {
        if (seen.has(p.accountId)) return false;
        seen.add(p.accountId);
        return true;
    });
}

function label(player: PlayerData): string {
    return `${player.handle} (${player.accountId})`;
}

function accountIdOf(text: string): number | undefined {
    return /^\d+$/.test(text.trim()) ? Number(text.trim()) : undefined;
}

// A player picked from the ones online or found by what is typed, or by an account id typed in. Holds its own state:
// remount it (a new key) to clear it.
export default function PlayerPicker({label: fieldLabel, onChange, onlineOptions, authHeader, size = 'small', sx}: PlayerPickerProps) {
    const [inputValue, setInputValue] = useState('');
    const [searchResults, setSearchResults] = useState<PlayerData[]>([]);
    const debounce = useRef<ReturnType<typeof setTimeout>>();
    const search = useRef<AbortController>();

    // No search answers after it is gone
    useEffect(() => () => {
        clearTimeout(debounce.current);
        search.current?.abort();
    }, []);

    const options = mergeUnique(onlineOptions, searchResults);

    const handleInputChange = (_: React.SyntheticEvent, text: string, reason: string) => {
        setInputValue(text);
        if (reason !== 'input') {
            return; // the label of a player just picked, or cleared
        }
        // Typing replaces a player picked before
        onChange(accountIdOf(text));
        clearTimeout(debounce.current);
        if (accountIdOf(text) === undefined && text.trim().length >= 2) {
            debounce.current = setTimeout(() => {
                search.current?.abort();
                const abort = new AbortController();
                search.current = abort;
                findPlayers(abort, authHeader, text.trim())
                    .then(r => setSearchResults(r.data.players))
                    .catch(() => {});
            }, SEARCH_DELAY_MS);
        }
    };

    const handleChange = (_: React.SyntheticEvent, picked: PlayerData | string | null) => {
        if (!picked) {
            onChange(undefined);
        } else if (typeof picked === 'string') {
            // Entered as typed: an account id, or a handle of a listed player
            const byHandle = options.find(p => p.handle.toLowerCase() === picked.trim().toLowerCase());
            onChange(accountIdOf(picked) ?? byHandle?.accountId);
        } else {
            onChange(picked.accountId);
        }
    };

    return (
        <Autocomplete<PlayerData, false, false, true>
            freeSolo
            options={options}
            getOptionLabel={(option) => typeof option === 'string' ? option : label(option)}
            filterOptions={(opts, state) => {
                const input = state.inputValue.trim().toLowerCase();
                return input ? opts.filter(o => label(o).toLowerCase().includes(input)) : opts;
            }}
            inputValue={inputValue}
            onInputChange={handleInputChange}
            onChange={handleChange}
            size={size}
            sx={sx}
            renderInput={(params) => <TextField {...params} label={fieldLabel}/>}
        />
    );
}
