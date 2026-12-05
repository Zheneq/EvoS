import React from 'react';
import {Autocomplete, Avatar, Checkbox, Chip, SxProps, TextField} from '@mui/material';
import {CharacterType} from '../../lib/Evos';
import {characterIcon} from '../../lib/Resources';

// Not characters to play; the server refuses them, and any other it does not allow
const NOT_PLAYABLE = new Set<CharacterType>([
    CharacterType.None,
    CharacterType.PendingWillFill,
    CharacterType.FemaleWillFill,
    CharacterType.PunchingDummy,
    CharacterType.TestFreelancer1,
    CharacterType.TestFreelancer2,
    CharacterType.Last,
]);

const CHARACTER_OPTIONS = Object.values(CharacterType).filter(c => !NOT_PLAYABLE.has(c)).sort();

interface CharacterPickerProps {
    // In the order picked
    characters: CharacterType[];
    onChange: (characters: CharacterType[]) => void;
    // The most that can be picked
    max?: number;
    // Offered but not pickable: picked elsewhere
    taken?: CharacterType[];
    label?: string;
    size?: 'small' | 'medium';
    sx?: SxProps;
}

export default function CharacterPicker(
    {characters, onChange, max, taken = [], label = 'Characters', size = 'small', sx}: CharacterPickerProps) {
    const full = max !== undefined && characters.length >= max;

    return (
        <Autocomplete<CharacterType, true, false, false>
            multiple
            disableCloseOnSelect
            options={CHARACTER_OPTIONS}
            value={characters}
            onChange={(_, picked) => onChange(picked)}
            getOptionDisabled={(option) => !characters.includes(option) && (full || taken.includes(option))}
            size={size}
            sx={sx}
            renderValue={(picked, getItemProps) =>
                picked.map((character, index) => {
                    const {key, ...itemProps} = getItemProps({index});
                    return (
                        <Chip
                            key={key}
                            {...itemProps}
                            label={character}
                            size="small"
                            avatar={<Avatar src={characterIcon(character)}/>}
                        />
                    );
                })
            }
            renderOption={({key, ...props}, option, {selected}) => (
                <li key={key} {...props}>
                    <Checkbox size="small" checked={selected} sx={{mr: 1, p: 0}}/>
                    <Avatar src={characterIcon(option)} sx={{width: 20, height: 20, mr: 1}}/>
                    {option}
                </li>
            )}
            renderInput={(params) => <TextField {...params} label={label}/>}
        />
    );
}
