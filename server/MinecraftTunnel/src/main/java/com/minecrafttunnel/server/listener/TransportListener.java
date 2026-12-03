package com.minecrafttunnel.server.listener;

import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.logging.Logger;

import org.bukkit.entity.Player;
import org.bukkit.event.EventHandler;
import org.bukkit.event.Listener;
import org.bukkit.plugin.messaging.PluginMessageListener;

import com.minecrafttunnel.server.config.PluginConfig;
import com.minecrafttunnel.server.handler.TransportHandler;
import com.minecrafttunnel.server.session.SessionRegistry;
import com.minecrafttunnel.server.session.TransportSession;

/**
 * Bridges Bukkit events to the MTN transport handler.
 *
 * Contract: nothing here does protocol work on the main thread. Payload bytes
 * are submitted to the transport executor; Bukkit messaging registration
 * happens in the plugin class.
 */
public final class TransportListener implements Listener, PluginMessageListener {

    private final PluginConfig config;
    private final SessionRegistry registry;
    private final ExecutorService executor;
    private final TransportHandler handler;
    private final Logger log;

    public TransportListener(PluginConfig config, SessionRegistry registry,
                             ExecutorService executor, TransportHandler handler, Logger log) {
        this.config = config;
        this.registry = registry;
        this.executor = executor;
        this.handler = handler;
        this.log = log;
    }

    @EventHandler
    public void onJoin(org.bukkit.event.player.PlayerJoinEvent event) {
        Player player = event.getPlayer();
        long now = System.currentTimeMillis();
        TransportSession session = new TransportSession(
                player.getUniqueId(),
                config.maxMessageSize(),
                config.maxReassembledSize(),
                config.maxPendingFragments(),
                config.fragmentTimeoutSeconds() * 1000L,
                config.rateCapacity(),
                config.rateRefillPerSecond(),
                now,
                config.helloTimeoutSeconds() * 1000L);
        registry.create(player.getUniqueId(), session);
        log.info("[MinecraftTunnel] player joined: " + player.getName() + " (" + player.getUniqueId()
                + "), transport session AWAIT_HELLO");
    }

    @EventHandler
    public void onQuit(org.bukkit.event.player.PlayerQuitEvent event) {
        UUID id = event.getPlayer().getUniqueId();
        String name = event.getPlayer().getName();
        executor.submit(() -> {
            TransportSession removed = registry.remove(id);
            if (removed != null) {
                removed.close();
                log.info("[MinecraftTunnel] player left: " + name + ", "
                        + (removed.state() == TransportSession.State.ESTABLISHED
                        ? "transport session was ESTABLISHED" : "transport session not established")
                        + ", " + removed.statsLine());
            }
        });
    }

    /**
     * Invoked by Bukkit for the registered channel on the main thread.
     * {@code message} is the full Custom Payload body — may contain several
     * MTN messages (B.4); handing it to the executor is the only work done here.
     */
    @Override
    public void onPluginMessageReceived(String channel, Player player, byte[] message) {
        if (!channel.equalsIgnoreCase(config.channel())) {
            return;
        }
        UUID id = player.getUniqueId();
        if (executor.isShutdown()) {
            return;
        }
        executor.submit(() -> {
            try {
                handler.onPayload(id, message);
            } catch (RuntimeException e) {
                log.warning("[MinecraftTunnel] unexpected transport failure for " + id + ": " + e);
            }
        });
    }
}
