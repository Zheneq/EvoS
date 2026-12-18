import React from 'react';
import {Box, Button, Typography} from '@mui/material';
import AddRoundedIcon from '@mui/icons-material/AddRounded';
import ExpandLessRoundedIcon from '@mui/icons-material/ExpandLessRounded';

interface SectionHeaderProps {
    icon: React.ReactNode;
    title: string;
    action?: React.ReactNode;
    children?: React.ReactNode;
}

export default function SectionHeader({icon, title, action, children}: SectionHeaderProps) {
    return (
        <Box
            sx={{
                display: 'flex',
                flexDirection: {xs: 'column', md: 'row'},
                justifyContent: 'space-between',
                alignItems: {xs: 'flex-start', md: 'center'},
                gap: 2,
                mb: 2,
            }}
        >
            <Box>
                <Box sx={{display: 'flex', alignItems: 'center', gap: 1, mb: 0.5}}>
                    {icon}
                    <Typography variant="h5" component="h2" sx={{fontWeight: 700}}>{title}</Typography>
                </Box>
                {children && <Typography variant="body2" color="text.secondary">{children}</Typography>}
            </Box>
            {action && <Box sx={{flexShrink: 0}}>{action}</Box>}
        </Box>
    );
}

interface FormToggleProps {
    label: string;
    open: boolean;
    onToggle: () => void;
}

export function FormToggle({label, open, onToggle}: FormToggleProps) {
    return (
        <Button
            variant={open ? 'outlined' : 'contained'}
            size="small"
            startIcon={open ? <ExpandLessRoundedIcon/> : <AddRoundedIcon/>}
            onClick={onToggle}
        >
            {label}
        </Button>
    );
}
