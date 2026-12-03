package com.minecrafttunnel.server;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.ThreadFactory;

import org.bukkit.Bukkit;
import org.bukkit.command.Command;
import org.bukkit.command.CommandSender;
import org.bukkit.entity.Player;
import org.bukkit.plugin.java.JavaPlugin;

import com.minecrafttunnel.server.config.PluginConfig;
import com.minecrafttunnel.server.handler.TransportHandler;
import com.minecrafttunnel.server.listener.TransportListener;
import com.minecrafttunnel.server.session.SessionRegistry;
import com.minecrafttunnel.server.session.TransportSession;

/**
 * Entry point of the MinecraftTunnel Paper plugin.
 *
 * Threading model:
 * <ul>
 *   <li>Minecraft main thread: Bukkit events only. Payload bytes are copied
 *       and submitted to the transport executor.</li>
 *   <li>Transport executor (single thread): all MTN parsing, crypto, session
 *       state and reassembly — keeps heavy work off the main thread and
 *       serializes session mutation.</li>
 *   <li>Outbound sink: schedules {@code sendPluginMessage} back on the main
 *       thread (Bukkit requirement).</li>
 * </ul>
 */
public final class MinecraftTunnelPlugin extends JavaPlugin {

    private PluginConfig transportConfig;
    private SessionRegistry registry;
    private TransportHandler handler;
    private ExecutorService transportExecutor;
    private TransportListener listener;
    private int housekeepingTaskId = -1;

    @Override
    public void onEnable() {
        saveDefaultConfig();
        loadTransportConfig();

        ThreadFactory factory = r -> {
            Thread t = new Thread(r, "MinecraftTunnel-Transport");
            t.setDaemon(true);
            return t;
        };
        transportExecutor = Executors.newSingleThreadExecutor(factory);

        registry = new SessionRegistry();
        handler = new TransportHandler(transportConfig, registry, this::deliverToPlayer, getLogger());
        listener = new TransportListener(transportConfig, registry, transportExecutor, handler, getLogger());

        getServer().getPluginManager().registerEvents(listener, this);
        registerChannels();

        // Housekeeping every 20 s on the transport thread (never on main).
        housekeepingTaskId = Bukkit.getScheduler().runTaskTimerAsynchronously(this, () -> {
            if (!transportExecutor.isShutdown()) {
                transportExecutor.submit(handler::housekeeping);
            }
        }, 40L, 400L).getTaskId();

        getLogger().info("[MinecraftTunnel] enabled. Channel: " + transportConfig.channel()
                + ", max message: " + transportConfig.maxMessageSize() + " B"
                + ", rate: " + transportConfig.rateCapacity() + "/"
                + String.format("%.0f", transportConfig.rateRefillPerSecond()) + "s"
                + ", keyId: " + shortKeyId());
    }

    @Override
    public void onDisable() {
        if (housekeepingTaskId != -1) {
            Bukkit.getScheduler().cancelTask(housekeepingTaskId);
        }
        if (registry != null) {
            registry.closeAll();
        }
        if (transportExecutor != null) {
            transportExecutor.shutdown();
            try {
                if (!transportExecutor.awaitTermination(2, java.util.concurrent.TimeUnit.SECONDS)) {
                    transportExecutor.shutdownNow();
                }
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
                transportExecutor.shutdownNow();
            }
        }
        getLogger().info("[MinecraftTunnel] disabled, transport sessions closed");
    }

    private void loadTransportConfig() {
        transportConfig = PluginConfig.load(getConfig(), getDataFolder().toPath(), getLogger());
    }

    private void registerChannels() {
        var messenger = getServer().getMessenger();
        messenger.registerIncomingPluginChannel(this, transportConfig.channel(), listener);
        messenger.registerOutgoingPluginChannel(this, transportConfig.channel());
    }

    /** Sends already-encoded MTN stream bytes; must run on the main thread. */
    private void deliverToPlayer(java.util.UUID playerId, byte[] streamBytes) {
        if (!Bukkit.isPrimaryThread()) {
            Bukkit.getScheduler().runTask(this, () -> deliverToPlayer(playerId, streamBytes));
            return;
        }
        Player player = Bukkit.getPlayer(playerId);
        if (player == null || !player.isOnline()) {
            return;
        }
        try
        {
            // Paper forwards server -> client payloads only on channels the
            // client announced via minecraft:register (sendPluginMessage is
            // void, so a silent drop shows up as a client-side timeout).
            player.sendPluginMessage(this, transportConfig.channel(), streamBytes);
            getLogger().info("[MinecraftTunnel] payload -> " + player.getName() + " "
                    + streamBytes.length + " B on " + transportConfig.channel());
        } catch (RuntimeException e) {
            getLogger().warning("[MinecraftTunnel] failed to send payload to " + player.getName()
                    + ": " + e.getMessage());
        }
    }

    private String shortKeyId() {
        byte[] keyId = com.minecrafttunnel.server.crypto.TransportCrypto.deriveKeyId(transportConfig.secret());
        StringBuilder sb = new StringBuilder(8);
        for (int i = 0; i < 4; i++) {
            sb.append(String.format("%02x", keyId[i]));
        }
        return sb.toString();
    }

    // --- /mtn ---

    @Override
    public boolean onCommand(CommandSender sender, Command command, String label, String[] args) {
        if (!sender.hasPermission("minecrafttunnel.admin")) {
            sender.sendMessage("No permission.");
            return true;
        }
        if (args.length >= 1 && args[0].equalsIgnoreCase("reload")) {
            reloadConfig();
            loadTransportConfig();
            registry.closeAll();
            sender.sendMessage("[MinecraftTunnel] config reloaded; all transport sessions reset.");
            return true;
        }
        sender.sendMessage("[MinecraftTunnel] v" + getDescription().getVersion()
                + " channel=" + transportConfig.channel());
        sender.sendMessage("Transport sessions: " + registry.size());
        for (TransportSession s : registry.all()) {
            Player p = Bukkit.getPlayer(s.player());
            String name = p != null ? p.getName() : s.player().toString();
            sender.sendMessage("  " + name + " — " + s.state() + ", " + s.statsLine());
        }
        return true;
    }

    // --- accessors for the listener ---

    public TransportHandler handler() {
        return handler;
    }

    public PluginConfig transportConfig() {
        return transportConfig;
    }

    public ExecutorService transportExecutor() {
        return transportExecutor;
    }
}
