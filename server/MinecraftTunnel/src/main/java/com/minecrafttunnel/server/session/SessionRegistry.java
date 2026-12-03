package com.minecrafttunnel.server.session;

import java.util.ArrayList;
import java.util.Collection;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Registry of transport sessions by player UUID. The Minecraft server owns
 * game connections; this registry owns only MTN transport state.
 */
public final class SessionRegistry {

    private final Map<UUID, TransportSession> sessions = new ConcurrentHashMap<>();

    public TransportSession create(UUID player, TransportSession session) {
        TransportSession previous = sessions.put(player, session);
        if (previous != null) {
            previous.close();
        }
        return session;
    }

    public TransportSession get(UUID player) {
        return sessions.get(player);
    }

    public TransportSession remove(UUID player) {
        return sessions.remove(player);
    }

    public Collection<TransportSession> all() {
        return new ArrayList<>(sessions.values());
    }

    /** Snapshot of established sessions excluding one player (for forwarding). */
    public List<TransportSession> establishedExcluding(UUID excluded) {
        List<TransportSession> out = new ArrayList<>();
        for (TransportSession s : sessions.values()) {
            if (!s.player().equals(excluded) && s.state() == TransportSession.State.ESTABLISHED) {
                out.add(s);
            }
        }
        return out;
    }

    public int size() {
        return sessions.size();
    }

    public void closeAll() {
        for (TransportSession s : sessions.values()) {
            s.close();
        }
        sessions.clear();
    }
}
