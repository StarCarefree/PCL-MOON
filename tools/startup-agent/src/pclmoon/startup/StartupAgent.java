package pclmoon.startup;

import java.io.InputStream;
import java.lang.instrument.Instrumentation;
import java.net.URI;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.jar.JarFile;

public final class StartupAgent {
    public static void premain(String options, Instrumentation instrumentation) {
        if (Boolean.getBoolean("pclmoon.startup.disabled")) return;
        Class<?> cache = null;
        try {
            int feature = Runtime.version().feature();
            if ((feature != 17 && feature != 21) || !instrumentation.isRetransformClassesSupported()) {
                System.err.println("[PCL-MOON Startup] unsupported JVM; using original lookup");
                return;
            }
            boolean forgeOnly = feature == 17 || Boolean.getBoolean("pclmoon.startup.jdkLookup.disabled");
            boolean mmcss = System.getProperty("os.name", "").startsWith("Windows")
                && !Boolean.getBoolean("pclmoon.startup.mmcss.disabled");
            boolean forgeDisabled = Boolean.getBoolean("pclmoon.startup.forgeCache.disabled")
                || Boolean.getBoolean("pclmoon.startup.forgeFastRead.disabled");
            if (forgeOnly && !mmcss && forgeDisabled) return;
            Path helper = extractHelper();
            instrumentation.appendToBootstrapClassLoaderSearch(new JarFile(helper.toFile()));
            if (!forgeOnly) cache = Class.forName("pclmoon.startup.NegativeCache", true, null);
            Module helperModule = forgeOnly
                ? Class.forName("pclmoon.startup.ForgeDirectRead", false, null).getModule() : cache.getModule();
            Module javaBase = Object.class.getModule();
            Map<String, Set<Module>> exports = new java.util.HashMap<>(Map.of(
                "jdk.internal.org.objectweb.asm", Set.of(StartupAgent.class.getModule()),
                "jdk.internal.org.objectweb.asm.tree", Set.of(StartupAgent.class.getModule())));
            if (!forgeOnly) exports.put("jdk.internal.loader", Set.of(helperModule));
            instrumentation.redefineModule(javaBase, Set.of(helperModule), exports,
                forgeOnly ? Collections.emptyMap() : Map.of("jdk.internal.loader", Set.of(helperModule)),
                Collections.emptySet(), Collections.emptyMap());
            MmcssTransformer mmcssTransformer = mmcss ? prepareMmcss(instrumentation, helperModule) : null;
            long duration = Math.max(1000, Math.min(120000, Long.getLong("pclmoon.startup.durationMs", 60000L)));
            ForgeReadTransformer forgeTransformer = forgeDisabled
                ? null : prepareForgeDirectRead(instrumentation, helperModule, duration, forgeOnly);
            if (mmcssTransformer != null || forgeTransformer != null) {
                retransformLoaded(instrumentation, mmcssTransformer, forgeTransformer);
            }
            if (forgeOnly) {
                System.err.println(feature == 17
                    ? "[PCL-MOON Startup] Java 17 Forge-only path; JDK lookup caches not installed"
                    : "[PCL-MOON Startup] JDK lookup caches disabled; Forge-only path");
                return;
            }
            cache.getMethod("start", long.class).invoke(null, duration);
            LookupTransformer transformer = new LookupTransformer();
            // Java 17 still has JarIndex-driven implicit classpaths. Keep that whole-path
            // optimization off until its distinct semantics have their own coverage.
            ClassPathTransformer classpaths = feature != 21
                || Boolean.getBoolean("pclmoon.startup.classpathCache.disabled") ? null : new ClassPathTransformer();
            boolean installed = false;
            instrumentation.addTransformer(transformer, true);
            try {
                if (classpaths != null) instrumentation.addTransformer(classpaths, true);
                instrumentation.retransformClasses(Class.forName("jdk.internal.loader.URLClassPath$JarLoader"),
                    java.util.zip.ZipFile.class, Class.forName("jdk.internal.loader.URLClassPath"));
                if (transformer.lookups != 1 || transformer.closeHooks != 1) {
                    cache.getMethod("stop").invoke(null);
                    System.err.println("[PCL-MOON Startup] unknown JDK layout; cache disabled");
                    return;
                }
                if (classpaths != null) {
                    if (classpaths.searches == 2 && classpaths.mutations == 2 && classpaths.manifests == 1) {
                        cache.getMethod("activateClasspaths").invoke(null);
                        System.err.println("[PCL-MOON Startup] versioned classpath miss cache enabled");
                    } else System.err.println("[PCL-MOON Startup] unknown classpath layout; classpath cache disabled");
                }
                installed = true;
            } finally {
                if (!installed) {
                    instrumentation.removeTransformer(transformer);
                    if (classpaths != null) instrumentation.removeTransformer(classpaths);
                }
            }
            System.err.println("[PCL-MOON Startup] bounded JAR miss cache enabled for " + duration + " ms");
        } catch (Throwable error) {
            try { if (cache != null) cache.getMethod("stop").invoke(null); }
            catch (Throwable ignored) { }
            // An optional optimization must never abort premain or expose command-line credentials.
            System.err.println("[PCL-MOON Startup] unavailable (" + error.getClass().getSimpleName() + "); using original lookup");
        }
    }

    private static Path agentFile() throws Exception {
        URI source = StartupAgent.class.getProtectionDomain().getCodeSource().getLocation().toURI();
        if (!"file".equalsIgnoreCase(source.getScheme())) throw new IllegalStateException("Agent JAR is not a file");
        return Path.of(source);
    }

    private static Path resolveTarget(Path agentJar, String prefix, String tag, String suffix) {
        Path directory = agentJar.getParent();
        if (directory == null) throw new IllegalStateException("Agent JAR has no parent directory");
        return directory.resolve(prefix + tag + suffix);
    }

    private static Path extractHelper() throws Exception {
        return extractResource("/bootstrap-helper.jar", "pcl-moon-startup-helper-", ".jar",
            BuildMeta.HELPER_TAG, BuildMeta.HELPER_SIZE);
    }

    private static Path extractResource(String resource, String prefix, String suffix,
            String expectedTag, long expectedSize) throws Exception {
        if (StartupAgent.class.getResource(resource) == null) throw new IllegalStateException("Missing resource: " + resource);
        Path target = resolveTarget(agentFile(), prefix, expectedTag, suffix);
        if (Files.isRegularFile(target) && Files.size(target) == expectedSize) return target;
        byte[] bytes;
        try (InputStream input = StartupAgent.class.getResourceAsStream(resource)) {
            if (input == null) throw new IllegalStateException("Missing resource: " + resource);
            bytes = input.readAllBytes();
        }
        Path pending = target.resolveSibling(target.getFileName() + "." + UUID.randomUUID().toString().replace("-", "") + ".tmp");
        Files.write(pending, bytes);
        try {
            Files.move(pending, target, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
        } catch (java.io.IOException moveFailure) {
            // Another JVM may hold the target open; a matching existing file is just as good.
            Files.deleteIfExists(pending);
            if (Files.isRegularFile(target) && Files.size(target) == expectedSize) return target;
            throw moveFailure;
        }
        return target;
    }

    private static MmcssTransformer prepareMmcss(Instrumentation instrumentation, Module helperModule) {
        MmcssTransformer transformer = null;
        try {
            String arch = System.getProperty("os.arch", "");
            String platform;
            String tag;
            long size;
            switch (arch) {
                case "amd64", "x86_64" -> {
                    platform = "windows-x64";
                    tag = BuildMeta.MMCSS_X64_TAG;
                    size = BuildMeta.MMCSS_X64_SIZE;
                }
                case "aarch64", "arm64" -> {
                    platform = "windows-arm64";
                    tag = BuildMeta.MMCSS_ARM64_TAG;
                    size = BuildMeta.MMCSS_ARM64_SIZE;
                }
                default -> { return null; }
            }
            String resource = "/native/" + platform + "/mmcss.dll";
            if (StartupAgent.class.getResource(resource) == null) {
                throw new IllegalStateException("Missing native bridge: " + resource);
            }
            Path agentJar = agentFile();
            Path target = resolveTarget(agentJar, "pcl-moon-mmcss-", tag, ".dll");
            Class.forName("pclmoon.startup.Mmcss", true, null)
                .getMethod("configureDeferred", String.class, String.class, String.class, long.class)
                .invoke(null, agentJar.toAbsolutePath().toString(), resource, target.toAbsolutePath().toString(), size);
            transformer = new MmcssTransformer(instrumentation, helperModule);
            instrumentation.addTransformer(transformer, true);
            System.err.println("[PCL-MOON MMCSS] awaiting presentation thread (Games)");
            return transformer;
        } catch (Throwable ignored) {
            if (transformer != null) instrumentation.removeTransformer(transformer);
            System.err.println("[PCL-MOON MMCSS] unavailable; original scheduling retained");
            return null;
        }
    }

    private static ForgeReadTransformer prepareForgeDirectRead(
            Instrumentation instrumentation, Module helperModule, long duration, boolean forgeOnly) {
        if (forgeOnly && Boolean.getBoolean("pclmoon.startup.metrics")) {
            Thread reporter = new Thread(() -> {
                try { Thread.sleep(duration); } catch (InterruptedException ignored) { Thread.currentThread().interrupt(); }
                try {
                    System.err.println("[pcl-moon-startup] "
                        + Class.forName("pclmoon.startup.ForgeDirectRead", false, null).getMethod("summary").invoke(null));
                } catch (Throwable ignored) { }
            }, "pcl-moon-forge-direct-read-metrics");
            reporter.setDaemon(true);
            reporter.start();
        }
        ForgeReadTransformer transformer = null;
        try {
            Class.forName("pclmoon.startup.ForgeDirectRead", true, null);
            transformer = new ForgeReadTransformer(instrumentation, helperModule);
            instrumentation.addTransformer(transformer, true);
            return transformer;
        } catch (Throwable unavailable) {
            if (transformer != null) instrumentation.removeTransformer(transformer);
            System.err.println("[PCL-MOON Startup] Forge direct read unavailable; original reads retained");
            return null;
        }
    }

    private static void retransformLoaded(Instrumentation instrumentation,
            MmcssTransformer mmcssTransformer, ForgeReadTransformer forgeTransformer) {
        List<Class<?>> mmcssTargets = null;
        List<Class<?>> forgeTargets = null;
        for (Class<?> type : instrumentation.getAllLoadedClasses()) {
            String name = type.getName();
            if (mmcssTransformer != null
                    && (name.equals("org.lwjgl.glfw.GLFW") || name.equals("org.lwjgl.opengl.Display"))
                    && instrumentation.isModifiableClass(type)) {
                if (mmcssTargets == null) mmcssTargets = new ArrayList<>(2);
                mmcssTargets.add(type);
            } else if (forgeTransformer != null
                    && name.equals("cpw.mods.cl.ModuleClassLoader")
                    && instrumentation.isModifiableClass(type)) {
                if (forgeTargets == null) forgeTargets = new ArrayList<>(1);
                forgeTargets.add(type);
            }
        }
        if (mmcssTargets != null) {
            try {
                instrumentation.retransformClasses(mmcssTargets.toArray(new Class<?>[0]));
            } catch (Throwable ignored) {
                instrumentation.removeTransformer(mmcssTransformer);
                System.err.println("[PCL-MOON MMCSS] unavailable; original scheduling retained");
            }
        }
        if (forgeTargets != null) {
            try {
                instrumentation.retransformClasses(forgeTargets.toArray(new Class<?>[0]));
            } catch (Throwable ignored) {
                instrumentation.removeTransformer(forgeTransformer);
                System.err.println("[PCL-MOON Startup] Forge direct read unavailable; original reads retained");
            }
        }
    }
}
