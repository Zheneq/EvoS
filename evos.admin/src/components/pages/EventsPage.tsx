import React, {useEffect, useState} from 'react';
import {Box, Button, Typography} from '@mui/material';
import {useAuthHeader} from 'react-auth-kit';
import EmojiEventsRoundedIcon from '@mui/icons-material/EmojiEventsRounded';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import {getStatus, PlayerData} from '../../lib/Evos';
import TournamentSection from '../controls/TournamentSection';
import MatchEventsSection from '../controls/MatchEventsSection';
import MapPickBanSection from '../controls/MapPickBanSection';
import PromptsSection from '../controls/PromptsSection';

// Pick/ban captains take a turn in a minute or two, so every list is read again this often
const REFRESH_MS = 5000;

export default function EventsPage() {
    // Each change has every section read its list again
    const [refresh, setRefresh] = useState(0);
    const [onlinePlayers, setOnlinePlayers] = useState<PlayerData[]>([]);

    const authHeader = useAuthHeader()();

    useEffect(() => {
        const id = setInterval(() => setRefresh(r => r + 1), REFRESH_MS);
        return () => clearInterval(id);
    }, []);

    useEffect(() => {
        getStatus(authHeader)
            .then(resp => setOnlinePlayers(resp.data.players))
            .catch(() => {});
    }, [authHeader, refresh]);

    return (
        <Box sx={{width: '100%', display: 'flex', flexDirection: 'column', gap: 4}}>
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
                            Events
                        </Typography>
                    </Box>
                    <Typography variant="body2" color="text.secondary">
                        What tournaments are run with: the bot that registers teams, matches between two fixed teams,
                        the captains' map bans and picks, and yes/no questions to players.
                    </Typography>
                </Box>
                <Button variant="outlined" size="small" startIcon={<RefreshRoundedIcon/>}
                        onClick={() => setRefresh(r => r + 1)}>
                    Refresh
                </Button>
            </Box>

            <TournamentSection refresh={refresh}/>
            <MatchEventsSection refresh={refresh} onlinePlayers={onlinePlayers}/>
            <MapPickBanSection refresh={refresh} onlinePlayers={onlinePlayers}/>
            <PromptsSection refresh={refresh} onlinePlayers={onlinePlayers}/>
        </Box>
    );
}
