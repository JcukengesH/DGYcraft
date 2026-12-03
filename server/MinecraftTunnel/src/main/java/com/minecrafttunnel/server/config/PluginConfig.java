package com.minecrafttunnel.server.config;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.security.SecureRandom;
import java.util.Base64;
import java.util.logging.Logger;

import org.bukkit.configuration.file.FileConfiguration;

/**
 * Parsed plugin configuration (config.yml) and transport secret resolution.
 *
 * Secret precedence (never stored in source code):
 * <ol>
 *   <li>Environment variable {@code MINECRAFTTUNNEL_SECRET} (base64, 32 bytes)</li>
 *   <li>File {@code secret-key-file} (base64)</li>
 *   <li>Auto-generated random key, written to {@code secret-key-file} (0600)</li>
 * </ol>
 */
public final class PluginConfig {

    public static final String DEFAULT_CHANNEL = "minecrafttunnel:transport";

    private String channel;
    private int maxMessageSize;
    private int maxReassembledSize;
    private int maxFragmentBody;
    private int rateCapacity;
    private double rateRefillPerSecond;
    private long helloTimeoutSeconds;
    private long idleTimeoutSeconds;
    private long fragmentTimeoutSeconds;
    private int maxPendingFragments;
    private boolean echoData;
    private boolean forwardData;
    private boolean verboseLogging;
    private byte[] secret;

    public static PluginConfig load(FileConfiguration cfg, Path dataFolder, Logger log) {        PluginConfig c = new PluginConfig();
        c.channel = cfg.getString("channel", DEFAULT_CHANNEL);
        c.maxMessageSize = clampInt(cfg.getInt("max-message-size", 16384), 64, 32767, "max-message-size", log);
        c.maxReassembledSize = clampInt(cfg.getInt("max-reassembled-size", 1024 * 1024),
                c.maxMessageSize, 8 * 1024 * 1024, "max-reassembled-size", log);
        c.maxFragmentBody = clampInt(cfg.getInt("max-fragment-body", 8192),
                64, Math.max(64, c.maxMessageSize - 14 - 12 - 32), "max-fragment-body", log);
        c.rateCapacity = clampInt(cfg.getInt("rate-limit.capacity", 128), 1, 100_000, "rate-limit.capacity", log);
        c.rateRefillPerSecond = Math.max(0.1, cfg.getDouble("rate-limit.refill-per-second", 128.0));
        c.helloTimeoutSeconds = clampLong(cfg.getLong("hello-timeout-seconds", 10), 1, 3600, "hello-timeout-seconds", log);
        c.idleTimeoutSeconds = clampLong(cfg.getLong("idle-timeout-seconds", 300), 10, 86400, "idle-timeout-seconds", log);
        c.fragmentTimeoutSeconds = clampLong(cfg.getLong("fragment-timeout-seconds", 30), 1, 3600, "fragment-timeout-seconds", log);
        c.maxPendingFragments = clampInt(cfg.getInt("max-pending-reassemblies", 16), 1, 1024, "max-pending-reassemblies", log);
        c.echoData = cfg.getBoolean("echo-data", true);
        c.forwardData = cfg.getBoolean("forward-data", false);
        c.verboseLogging = cfg.getBoolean("verbose-logging", false);

        c.secret = loadSecret(cfg, dataFolder, log);
        return c;
    }

    private static byte[] loadSecret(FileConfiguration cfg, Path dataFolder, Logger log) {
        String fromEnv = System.getenv("MINECRAFTTUNNEL_SECRET");
        if (fromEnv != null && !fromEnv.isBlank()) {
            byte[] decoded = decodeSecret(fromEnv.trim());
            if (decoded != null) {
                log.info("[MinecraftTunnel] transport secret loaded from environment MINECRAFTTUNNEL_SECRET");
                return decoded;
            }
            log.warning("[MinecraftTunnel] MINECRAFTTUNNEL_SECRET present but invalid (need base64, 16..64 bytes); falling back to file");
        }

        String fileSetting = cfg.getString("secret-key-file", "secret.key");
        Path secretPath = resolveSecretPath(dataFolder, fileSetting);
        if (Files.exists(secretPath)) {
            try {
                String value = Files.readString(secretPath, StandardCharsets.US_ASCII).trim();
                byte[] decoded = decodeSecret(value);
                if (decoded != null) {
                    log.info("[MinecraftTunnel] transport secret loaded from " + secretPath);
                    return decoded;
                }
                log.warning("[MinecraftTunnel] secret file " + secretPath + " is not valid base64 of 16..64 bytes; regenerating");
            } catch (IOException e) {
                throw new IllegalStateException("Cannot read secret file " + secretPath, e);
            }
        }

        byte[] generated = new byte[32];
        new SecureRandom().nextBytes(generated);
        try {
            if (secretPath.getParent() != null) {
                Files.createDirectories(secretPath.getParent());
            }
            Files.writeString(secretPath, Base64.getEncoder().encodeToString(generated) + System.lineSeparator(),
                    StandardCharsets.US_ASCII);
            tryRestrictPermissions(secretPath, log);
            log.warning("[MinecraftTunnel] generated new transport secret at " + secretPath
                    + " — copy its base64 content to the client configuration (mt-secret).");
        } catch (IOException e) {
            log.severe("[MinecraftTunnel] cannot persist generated secret: " + e.getMessage());
        }
        return generated;
    }

    /** Resolves a secret file name either relative to the plugin data folder or absolute. */
    public static Path resolveSecretPath(Path dataFolder, String value) {
        if (value == null || value.isBlank()) {
            return dataFolder.resolve("secret.key");
        }
        Path p = Path.of(value);
        return p.isAbsolute() ? p : dataFolder.resolve(value);
    }

    static byte[] decodeSecret(String base64) {
        try {
            byte[] decoded = Base64.getDecoder().decode(base64);
            if (decoded.length < 16 || decoded.length > 64) {
                return null;
            }
            return decoded;
        } catch (IllegalArgumentException e) {
            return null;
        }
    }

    private static void tryRestrictPermissions(Path path, Logger log) {
        try {
            var perms = java.nio.file.attribute.PosixFilePermissions
                    .fromString("rw-------");
            Files.setPosixFilePermissions(path, perms);
        } catch (UnsupportedOperationException e) {
            log.info("[MinecraftTunnel] POSIX permissions unsupported (Windows). Protect "
                    + path.toAbsolutePath() + " with NTFS ACLs (only server service account may read).");
        } catch (IOException e) {
            log.warning("[MinecraftTunnel] could not restrict secret permissions: " + e);
        }
    }

    private static int clampInt(int value, int min, int max, String name, Logger log) {
        if (value < min || value > max) {
            int fixed = Math.max(min, Math.min(max, value));
            log.warning("[MinecraftTunnel] config " + name + "=" + value + " outside ["
                    + min + ", " + max + "], using " + fixed);
            return fixed;
        }
        return value;
    }

    private static long clampLong(long value, long min, long max, String name, Logger log) {
        if (value < min || value > max) {
            long fixed = Math.max(min, Math.min(max, value));
            log.warning("[MinecraftTunnel] config " + name + "=" + value + " outside ["
                    + min + ", " + max + "], using " + fixed);
            return fixed;
        }
        return value;
    }

    // --- getters ---

    /** In-memory config for unit tests (no YAML, no file IO). */
    public static PluginConfig forTests(byte[] psk) {
        PluginConfig c = new PluginConfig();
        c.channel = DEFAULT_CHANNEL;
        c.maxMessageSize = 16384;
        c.maxReassembledSize = 1024 * 1024;
        c.maxFragmentBody = 8192;
        c.rateCapacity = 10_000;
        c.rateRefillPerSecond = 10_000;
        c.helloTimeoutSeconds = 10;
        c.idleTimeoutSeconds = 300;
        c.fragmentTimeoutSeconds = 30;
        c.maxPendingFragments = 16;
        c.echoData = true;
        c.forwardData = false;
        c.verboseLogging = false;
        c.secret = psk.clone();
        return c;
    }

    public String channel() {
        return channel;
    }

    public int maxMessageSize() {
        return maxMessageSize;
    }

    public int maxReassembledSize() {
        return maxReassembledSize;
    }

    public int maxFragmentBody() {
        return maxFragmentBody;
    }

    public int rateCapacity() {
        return rateCapacity;
    }

    public double rateRefillPerSecond() {
        return rateRefillPerSecond;
    }

    public long helloTimeoutSeconds() {
        return helloTimeoutSeconds;
    }

    public long idleTimeoutSeconds() {
        return idleTimeoutSeconds;
    }

    public long fragmentTimeoutSeconds() {
        return fragmentTimeoutSeconds;
    }

    public int maxPendingFragments() {
        return maxPendingFragments;
    }

    public boolean echoData() {
        return echoData;
    }

    public boolean forwardData() {
        return forwardData;
    }

    public boolean verboseLogging() {
        return verboseLogging;
    }

    public byte[] secret() {
        return secret.clone();
    }
}
