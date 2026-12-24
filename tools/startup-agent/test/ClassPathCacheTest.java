import java.io.InputStream;
import java.lang.reflect.Method;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.Callable;
import java.util.concurrent.Executors;
import java.util.jar.Attributes;
import java.util.jar.JarEntry;
import java.util.jar.JarOutputStream;
import java.util.jar.Manifest;

/** Exercises the real JDK URLClassPath used by Fabric's Knot/Mixin parent lookups. */
public final class ClassPathCacheTest {
    public static final class Payload { public static String value() { return "unchanged"; } }
    private static int checks;
    private static final String CLASS = ClassPathCacheTest.class.getName() + "$Payload";
    private static final String ENTRY = CLASS.replace('.', '/') + ".class";
    private static void check(boolean value, String message) {
        checks++;
        if (!value) throw new AssertionError(message);
    }
    private static final class MutableLoader extends URLClassLoader {
        MutableLoader(URL... urls) { super(urls, null); }
        void append(URL url) { super.addURL(url); }
    }
    private static void jar(Path path, String entry, byte[] bytes, String manifestPath) throws Exception {
        Manifest manifest = new Manifest();
        manifest.getMainAttributes().put(Attributes.Name.MANIFEST_VERSION, "1.0");
        if (manifestPath != null) manifest.getMainAttributes().put(Attributes.Name.CLASS_PATH, manifestPath);
        try (JarOutputStream out = new JarOutputStream(Files.newOutputStream(path), manifest)) {
            if (entry != null) {
                out.putNextEntry(new JarEntry(entry)); out.write(bytes); out.closeEntry();
            }
        }
    }
    private static void absent(MutableLoader loader, String name) throws Exception {
        check(loader.getResource(name.replace('.', '/') + ".class") == null, "Missing class resource appeared");
        try { loader.loadClass(name); throw new AssertionError("Missing class loaded"); }
        catch (ClassNotFoundException expected) { check(expected.getMessage().equals(name), "Exception message changed"); }
    }
    public static void main(String[] args) throws Exception {
        if (Boolean.getBoolean("pclmoon.appcp.probe")) {
            Class<?> cache = Class.forName("pclmoon.startup.NegativeCache", true, null);
            Method metric = cache.getMethod("classMissHits");
            ClassLoader sys = ClassLoader.getSystemClassLoader();
            long before = (Long) metric.invoke(null);
            for (int i = 0; i < 40; i++)
                check(sys.getResource("appcp/absent/Probe" + i + ".class") == null, "AppClassLoader missing class appeared");
            check((Long) metric.invoke(null) - before >= 25, "AppClassLoader with sun.net.www.protocol.jar.Handler was not cached");
            System.out.println("PASS: AppClassLoader probe (" + checks + " checks)");
            return;
        }
        Path root = Path.of(args[0]);
        Files.createDirectories(root);
        Path empty = root.resolve("empty.jar"), payload = root.resolve("payload.jar");
        byte[] bytes;
        try (InputStream input = ClassPathCacheTest.class.getResourceAsStream("/" + ENTRY)) { bytes = input.readAllBytes(); }
        jar(empty, null, null, null); jar(payload, ENTRY, bytes, null);
        try (MutableLoader loader = new MutableLoader(empty.toUri().toURL())) {
            for (int i = 0; i < 100; i++) absent(loader, CLASS);
            if (Runtime.version().feature() == 21 && !Boolean.getBoolean("pclmoon.startup.disabled")
                    && !Boolean.getBoolean("pclmoon.startup.classpathCache.disabled")) {
                var metric = Class.forName("pclmoon.startup.NegativeCache", true, null).getMethod("classMissHits");
                long before = (Long) metric.invoke(null);
                for (int i = 0; i < 100; i++)
                    check(loader.getResource("first/query/Unique" + i + ".class") == null, "First-time missing class appeared");
                check((Long) metric.invoke(null) - before >= 90, "Aggregate must skip FIRST queries, not just repeated names");
            }
            // addURL invalidates all in-flight miss tickets before returning to the caller.
            loader.append(payload.toUri().toURL());
            check(loader.getResource(ENTRY) != null, "Appended JAR hidden by a cached miss");
            Class<?> loaded = loader.loadClass(CLASS);
            check(loaded.getMethod("value").invoke(null).equals("unchanged"), "Class bytes/initialization changed");
            check(loaded.getProtectionDomain().getCodeSource().getLocation().equals(payload.toUri().toURL()), "CodeSource changed");
            var workers = Executors.newFixedThreadPool(4);
            try {
                List<Callable<Boolean>> tasks = new ArrayList<>();
                for (int i = 0; i < 20; i++) tasks.add(() -> {
                    for (int j = 0; j < 300; j++) {
                        if (loader.getResource("missing/Concurrent.class") != null || loader.loadClass(CLASS) != loaded) return false;
                    }
                    return true;
                });
                for (var future : workers.invokeAll(tasks)) check(future.get(), "Concurrent class lookup changed");
            } finally { workers.shutdownNow(); }
            try { loader.getResource(null); throw new AssertionError("Null name accepted"); }
            catch (NullPointerException expected) { checks++; }
        }
        // Directories may change at any time; not just when addURL is called.
        Path directory = root.resolve("dynamic"); Files.createDirectories(directory);
        try (MutableLoader loader = new MutableLoader(directory.toUri().toURL(), empty.toUri().toURL())) {
            for (int i = 0; i < 10; i++) absent(loader, CLASS);
            Files.write(directory.resolve(ENTRY), bytes);
            check(loader.loadClass(CLASS).getMethod("value").invoke(null).equals("unchanged"), "Dynamic directory masked");
            Files.delete(directory.resolve(ENTRY));
        }
        // A manifest may add a dynamic directory not present in getURLs(). Never cache those misses,
        // and keep unrelated clean URLClassLoaders cached.
        Path manifestJar = root.resolve("manifest.jar");
        jar(manifestJar, null, null, "dynamic/");
        try (MutableLoader clean = new MutableLoader(empty.toUri().toURL());
                MutableLoader loader = new MutableLoader(manifestJar.toUri().toURL())) {
            for (int i = 0; i < 10; i++) absent(clean, CLASS);
            for (int i = 0; i < 10; i++) absent(loader, CLASS);
            Files.write(directory.resolve(ENTRY), bytes);
            check(loader.loadClass(CLASS).getMethod("value").invoke(null).equals("unchanged"), "Manifest directory masked");
            Files.delete(directory.resolve(ENTRY));
            if (Runtime.version().feature() == 21 && !Boolean.getBoolean("pclmoon.startup.disabled")
                    && !Boolean.getBoolean("pclmoon.startup.classpathCache.disabled")) {
                Method metric = Class.forName("pclmoon.startup.NegativeCache", true, null).getMethod("classMissHits");
                long before = (Long) metric.invoke(null);
                for (int i = 0; i < 20; i++)
                    check(clean.getResource("isolated/manifest/Unique" + i + ".class") == null, "Clean loader changed");
                check((Long) metric.invoke(null) - before >= 15, "Manifest loader disabled unrelated clean loader");
                try (MutableLoader mutator = new MutableLoader(empty.toUri().toURL())) {
                    mutator.append(payload.toUri().toURL());
                    before = (Long) metric.invoke(null);
                    for (int i = 0; i < 20; i++)
                        check(clean.getResource("isolated/append/Unique" + i + ".class") == null, "Clean loader changed after peer addURL");
                    check((Long) metric.invoke(null) - before >= 15, "Peer addURL invalidated unrelated clean loader");
                }
            }
        }
        if (Runtime.version().feature() == 21 && !Boolean.getBoolean("pclmoon.startup.disabled")
                && !Boolean.getBoolean("pclmoon.startup.classpathCache.disabled")) {
            Class<?> cache = Class.forName("pclmoon.startup.NegativeCache", true, null);
            Method metric = cache.getMethod("classMissHits");
            check(((Long) metric.invoke(null)) > 0, "No classpath scan avoided: optimization inactive");
            verifyAppClassLoader(root, empty, bytes);
            cache.getMethod("stop").invoke(null);
            try (MutableLoader loader = new MutableLoader(empty.toUri().toURL(), payload.toUri().toURL())) {
                check(loader.loadClass(CLASS).getMethod("value").invoke(null).equals("unchanged"), "Timeout fallback broken");
            }
        }
        System.out.println("PASS: " + checks + " class lookup, append, directory, manifest, concurrency and fallback checks");
    }

    private static void verifyAppClassLoader(Path root, Path empty, byte[] ignored) throws Exception {
        String agentArg = null;
        for (String arg : java.lang.management.ManagementFactory.getRuntimeMXBean().getInputArguments()) {
            if (arg.startsWith("-javaagent:") && !arg.contains("boundary-agent")) { agentArg = arg; break; }
        }
        if (agentArg == null) return;
        Path probeJar = root.resolve("appcp-probe.jar");
        String selfEntry = ClassPathCacheTest.class.getName().replace('.', '/') + ".class";
        byte[] selfBytes;
        try (InputStream in = ClassPathCacheTest.class.getResourceAsStream("/" + selfEntry)) { selfBytes = in.readAllBytes(); }
        try (JarOutputStream out = new JarOutputStream(Files.newOutputStream(probeJar))) {
            out.putNextEntry(new JarEntry(selfEntry)); out.write(selfBytes); out.closeEntry();
            out.putNextEntry(new JarEntry(ENTRY)); out.write(ignored); out.closeEntry();
        }
        String javaBin = Path.of(System.getProperty("java.home"), "bin", "java").toString();
        Process proc = new ProcessBuilder(javaBin, agentArg, "-Dpclmoon.startup.mmcss.disabled=true",
            "-Dpclmoon.startup.metrics=true", "-Dpclmoon.appcp.probe=true", "-Xverify:all",
            "-cp", probeJar.toString() + java.io.File.pathSeparator + empty.toString(),
            ClassPathCacheTest.class.getName(), "--appcp-probe")
            .inheritIO().start();
        check(proc.waitFor() == 0, "AppClassLoader probe subprocess failed");
    }
}
