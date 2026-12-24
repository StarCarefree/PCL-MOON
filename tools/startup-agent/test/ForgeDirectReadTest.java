import java.io.InputStream;
import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.lang.reflect.Proxy;
import java.nio.file.DirectoryStream;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import jdk.internal.org.objectweb.asm.ClassReader;
import jdk.internal.org.objectweb.asm.ClassWriter;
import jdk.internal.org.objectweb.asm.Handle;
import jdk.internal.org.objectweb.asm.Label;
import jdk.internal.org.objectweb.asm.MethodVisitor;
import jdk.internal.org.objectweb.asm.Opcodes;
import jdk.internal.org.objectweb.asm.Type;
import jdk.internal.org.objectweb.asm.tree.AbstractInsnNode;
import jdk.internal.org.objectweb.asm.tree.ClassNode;
import jdk.internal.org.objectweb.asm.tree.MethodInsnNode;
import jdk.internal.org.objectweb.asm.tree.MethodNode;

/** Transformer gating of the Forge direct-read hook, plus helper-JAR placement checks.
 * args[0] is an expendable fixture directory; args[1] is the tested agent JAR path. */
public final class ForgeDirectReadTest {
    private static final String LOADER = "cpw/mods/cl/ModuleClassLoader";
    private static final String HELPER = "pclmoon/startup/ForgeDirectRead";
    private static final String READ_DESC = "(Ljava/lang/module/ModuleReader;Ljava/lang/module/ModuleReference;Ljava/lang/String;)[B";
    private static final Handle LMF = new Handle(
        Opcodes.H_INVOKESTATIC, "java/lang/invoke/LambdaMetafactory", "metafactory",
        "(Ljava/lang/invoke/MethodHandles$Lookup;Ljava/lang/String;Ljava/lang/invoke/MethodType;"
        + "Ljava/lang/invoke/MethodType;Ljava/lang/invoke/MethodHandle;Ljava/lang/invoke/MethodType;)"
        + "Ljava/lang/invoke/CallSite;", false);
    private static int checks;

    private static void check(boolean condition, String message) {
        checks++;
        if (!condition) throw new AssertionError(message);
    }

    private static byte[] fixture(String name) throws Exception {
        try (InputStream stream = ForgeDirectReadTest.class.getResourceAsStream("/" + name + ".class")) {
            return stream == null ? null : stream.readAllBytes();
        }
    }

    private static List<Path> findByPrefix(Path directory, String glob) throws Exception {
        List<Path> found = new ArrayList<>();
        try (DirectoryStream<Path> stream = Files.newDirectoryStream(directory, glob)) {
            for (Path entry : stream) found.add(entry);
        }
        return found;
    }

    private static boolean hasHelperCall(byte[] bytes, String methodName, String desc, String helperMethod) {
        ClassNode node = new ClassNode();
        new ClassReader(bytes).accept(node, 0);
        for (MethodNode m : node.methods) {
            if (m.name.equals(methodName) && m.desc.equals(desc)) {
                for (AbstractInsnNode insn : m.instructions) {
                    if (insn instanceof MethodInsnNode call
                            && call.owner.equals(HELPER)
                            && call.name.equals(helperMethod)) {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static byte[] synthesizeOfficialLoader(boolean tamperRead) {
        ClassWriter cw = new ClassWriter(ClassWriter.COMPUTE_MAXS | ClassWriter.COMPUTE_FRAMES);
        cw.visit(Opcodes.V17, Opcodes.ACC_PUBLIC, LOADER, null, "java/lang/ClassLoader", null);

        MethodVisitor ch = cw.visitMethod(Opcodes.ACC_PRIVATE | Opcodes.ACC_STATIC, "closeHandler",
            "(Ljava/util/Optional;)Ljava/util/stream/Stream;", null, null);
        ch.visitCode();
        ch.visitInsn(Opcodes.ACONST_NULL);
        ch.visitInsn(Opcodes.ARETURN);
        ch.visitMaxs(0, 0);
        ch.visitEnd();

        Handle concat = new Handle(Opcodes.H_INVOKESTATIC, "java/lang/invoke/StringConcatFactory",
            "makeConcatWithConstants",
            "(Ljava/lang/invoke/MethodHandles$Lookup;Ljava/lang/String;Ljava/lang/invoke/MethodType;"
            + "Ljava/lang/String;[Ljava/lang/Object;)Ljava/lang/invoke/CallSite;", false);
        Handle openLam = new Handle(Opcodes.H_INVOKESTATIC, LOADER, "lambda$getClassBytes$0",
            "(Ljava/lang/String;Ljava/lang/module/ModuleReader;)Ljava/util/Optional;", false);
        Handle readAll = new Handle(Opcodes.H_INVOKEVIRTUAL, "java/io/InputStream", "readAllBytes", "()[B", false);
        Handle emptyBytes = new Handle(Opcodes.H_INVOKESTATIC, LOADER, "lambda$getClassBytes$1", "()[B", false);

        MethodVisitor gb = cw.visitMethod(Opcodes.ACC_PROTECTED, "getClassBytes", READ_DESC, null, null);
        gb.visitCode();
        if (tamperRead) {
            gb.visitMethodInsn(Opcodes.INVOKESTATIC, "java/lang/System", "gc", "()V", false);
        }
        gb.visitVarInsn(Opcodes.ALOAD, 3);
        gb.visitIntInsn(Opcodes.BIPUSH, '.');
        gb.visitIntInsn(Opcodes.BIPUSH, '/');
        gb.visitMethodInsn(Opcodes.INVOKEVIRTUAL, "java/lang/String", "replace", "(CC)Ljava/lang/String;", false);
        gb.visitInvokeDynamicInsn("makeConcatWithConstants", "(Ljava/lang/String;)Ljava/lang/String;", concat, "\u0001.class");
        gb.visitVarInsn(Opcodes.ASTORE, 4);
        gb.visitVarInsn(Opcodes.ALOAD, 1);
        gb.visitMethodInsn(Opcodes.INVOKESTATIC, "java/util/Optional", "of", "(Ljava/lang/Object;)Ljava/util/Optional;", false);
        gb.visitVarInsn(Opcodes.ALOAD, 4);
        gb.visitInvokeDynamicInsn("apply",
            "(Ljava/lang/String;)Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;", LMF,
            Type.getType("(Ljava/lang/Object;)Ljava/lang/Object;"), openLam,
            Type.getType("(Ljava/lang/module/ModuleReader;)Ljava/util/Optional;"));
        gb.visitMethodInsn(Opcodes.INVOKESTATIC, "cpw/mods/util/LambdaExceptionUtils", "rethrowFunction",
            "(Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;)Ljava/util/function/Function;", false);
        gb.visitMethodInsn(Opcodes.INVOKEVIRTUAL, "java/util/Optional", "flatMap",
            "(Ljava/util/function/Function;)Ljava/util/Optional;", false);
        gb.visitMethodInsn(Opcodes.INVOKESTATIC, LOADER, "closeHandler",
            "(Ljava/util/Optional;)Ljava/util/stream/Stream;", false);
        gb.visitVarInsn(Opcodes.ASTORE, 5);
        gb.visitVarInsn(Opcodes.ALOAD, 5);
        gb.visitInvokeDynamicInsn("apply",
            "()Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;", LMF,
            Type.getType("(Ljava/lang/Object;)Ljava/lang/Object;"), readAll,
            Type.getType("(Ljava/io/InputStream;)[B"));
        gb.visitMethodInsn(Opcodes.INVOKESTATIC, "cpw/mods/util/LambdaExceptionUtils", "rethrowFunction",
            "(Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;)Ljava/util/function/Function;", false);
        gb.visitMethodInsn(Opcodes.INVOKEINTERFACE, "java/util/stream/Stream", "map",
            "(Ljava/util/function/Function;)Ljava/util/stream/Stream;", true);
        gb.visitMethodInsn(Opcodes.INVOKEINTERFACE, "java/util/stream/Stream", "findFirst",
            "()Ljava/util/Optional;", true);
        gb.visitInvokeDynamicInsn("get", "()Ljava/util/function/Supplier;", LMF,
            Type.getType("()Ljava/lang/Object;"), emptyBytes, Type.getType("()[B"));
        gb.visitMethodInsn(Opcodes.INVOKEVIRTUAL, "java/util/Optional", "orElseGet",
            "(Ljava/util/function/Supplier;)Ljava/lang/Object;", false);
        gb.visitTypeInsn(Opcodes.CHECKCAST, "[B");
        gb.visitVarInsn(Opcodes.ASTORE, 6);
        gb.visitVarInsn(Opcodes.ALOAD, 5);
        Label done = new Label();
        gb.visitJumpInsn(Opcodes.IFNULL, done);
        gb.visitVarInsn(Opcodes.ALOAD, 5);
        gb.visitMethodInsn(Opcodes.INVOKEINTERFACE, "java/util/stream/Stream", "close", "()V", true);
        gb.visitLabel(done);
        gb.visitVarInsn(Opcodes.ALOAD, 6);
        gb.visitInsn(Opcodes.ARETURN);
        gb.visitMaxs(0, 0);
        gb.visitEnd();

        cw.visitEnd();
        return cw.toByteArray();
    }

    public static void main(String[] args) throws Exception {
        Class<?> direct = Class.forName("pclmoon.startup.ForgeDirectRead", true, null);
        Instrumentation instrumentation = (Instrumentation) Proxy.newProxyInstance(
                ForgeDirectReadTest.class.getClassLoader(), new Class<?>[] { Instrumentation.class },
                (proxy, method, methodArgs) -> {
                    if (method.getName().equals("getAllLoadedClasses")) return new Class<?>[0];
                    if (method.getName().equals("redefineModule")) return null;
                    throw new AssertionError("Unexpected instrumentation operation: " + method.getName());
                });
        ClassFileTransformer transformer = (ClassFileTransformer) Class.forName("pclmoon.startup.ForgeReadTransformer")
                .getConstructor(Instrumentation.class, Module.class).newInstance(instrumentation, direct.getModule());
        String readerName = "cpw/mods/cl/JarModuleFinder$JarModuleReader";
        byte[] loaderBytes = fixture(LOADER), readerBytes = fixture(readerName);
        check(loaderBytes != null && readerBytes != null, "Transformer fixtures were not compiled");
        check(transformer.transform(null, "unrelated/Type", null, null, loaderBytes) == null, "unmatched class stays unchanged");
        check(transformer.transform(null, LOADER, null, null, readerBytes) == null, "mismatched internal name stays unchanged");
        check(transformer.transform(null, readerName, null, null, readerBytes) == null, "reader close hook removed entirely");
        check(transformer.transform(null, null, LOADER, null, null, loaderBytes) == null, "unverified loader hash keeps original body");
        byte[] mutated = loaderBytes.clone();
        mutated[mutated.length - 1] ^= 1;
        check(transformer.transform(null, null, LOADER, null, null, mutated) == null, "mutated loader bytes refused");

        byte[] synthetic = synthesizeOfficialLoader(false);
        byte[] transformed = transformer.transform(null, null, LOADER, null, null, synthetic);
        check(transformed != null, "synthetic official loader must be transformed");
        check(hasHelperCall(transformed, "getClassBytes", READ_DESC, "read"), "missing direct-read hook");

        byte[] tampered = synthesizeOfficialLoader(true);
        check(transformer.transform(null, null, LOADER, null, null, tampered) == null,
            "tampered getClassBytes must be refused");

        // The helper JAR is content-named next to the agent JAR, stable across runs, never in %TEMP%.
        Path agent = Path.of(args[1]).toAbsolutePath().normalize();
        List<Path> helpers = findByPrefix(agent.getParent(), "pcl-moon-startup-helper-*");
        check(helpers.size() == 1, "expected exactly one pcl-moon-startup-helper-*.jar beside agent, found " + helpers);
        check(helpers.get(0).getFileName().toString().endsWith(".jar"), "helper must keep .jar suffix: " + helpers.get(0));
        check(findByPrefix(Path.of(System.getProperty("java.io.tmpdir")), "pcl-moon-startup-helper-*").isEmpty(),
            "helper must not be written under tmpdir");
        check(findByPrefix(agent.getParent(), "pcl-moon-mmcss-*").isEmpty(),
            "mmcss.dll extraction must be deferred until first presentation call");
        System.out.println("PASS: " + checks + " Forge direct-read gating and helper placement checks");
    }
}
