package pclmoon.startup;

import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.security.ProtectionDomain;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.concurrent.atomic.AtomicBoolean;
import jdk.internal.org.objectweb.asm.ClassReader;
import jdk.internal.org.objectweb.asm.ClassWriter;
import jdk.internal.org.objectweb.asm.Handle;
import jdk.internal.org.objectweb.asm.Opcodes;
import jdk.internal.org.objectweb.asm.tree.AbstractInsnNode;
import jdk.internal.org.objectweb.asm.tree.ClassNode;
import jdk.internal.org.objectweb.asm.tree.FieldInsnNode;
import jdk.internal.org.objectweb.asm.tree.InsnList;
import jdk.internal.org.objectweb.asm.tree.InsnNode;
import jdk.internal.org.objectweb.asm.tree.InvokeDynamicInsnNode;
import jdk.internal.org.objectweb.asm.tree.MethodInsnNode;
import jdk.internal.org.objectweb.asm.tree.MethodNode;
import jdk.internal.org.objectweb.asm.tree.VarInsnNode;

/** Method-body-only hook at Forge/NeoForge's raw read boundary, before transform/signature/defineClass. */
public final class ForgeReadTransformer implements ClassFileTransformer {
    private static final String LOADER = "cpw/mods/cl/ModuleClassLoader";
    private static final String HELPER = "pclmoon/startup/ForgeDirectRead";
    private static final String READ_DESC = "(Ljava/lang/module/ModuleReader;Ljava/lang/module/ModuleReference;Ljava/lang/String;)[B";
    private static final String CLOSE_HANDLER_DESC = "(Ljava/util/Optional;)Ljava/util/stream/Stream;";
    private static final AtomicBoolean LOGGED = new AtomicBoolean();
    private static final Set<String> VERIFIED_LOADER_SHA256 = Set.of(
        "b1717f6e0504bcc577e9fdf89655b015d788ea45e4214d65ede3e45f3c19cb66", // securejarhandler 1.0.3
        "1b117de41a56be15c64ea53b2f291f2d45ddd9be3775babf3ed2bdf210a8a934", // securejarhandler 1.0.8
        "62e3eaa069098d55f5da70e6dbc2a35a1e622d68804b2af6049583151bcb6f16", // securejarhandler 2.1.4 / 2.1.10
        "1ea195fe3b32c95e7232f49c14750b9245a664e3b66c89e298c31371d8b36376"  // securejarhandler 3.0.8
    );
    private static final Set<String> ALLOWED_READ_CALLS = Set.of(
        "java/lang/String.replace(CC)Ljava/lang/String;",
        "java/util/Optional.of(Ljava/lang/Object;)Ljava/util/Optional;",
        "cpw/mods/util/LambdaExceptionUtils.rethrowFunction(Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;)Ljava/util/function/Function;",
        "java/util/Optional.flatMap(Ljava/util/function/Function;)Ljava/util/Optional;",
        LOADER + ".closeHandler" + CLOSE_HANDLER_DESC,
        "java/util/stream/Stream.map(Ljava/util/function/Function;)Ljava/util/stream/Stream;",
        "java/util/stream/Stream.findFirst()Ljava/util/Optional;",
        "java/util/Optional.orElseGet(Ljava/util/function/Supplier;)Ljava/lang/Object;",
        "java/util/stream/Stream.close()V",
        "java/lang/Throwable.addSuppressed(Ljava/lang/Throwable;)V"
    );
    private final Instrumentation instrumentation;
    private final Module helperModule;

    public ForgeReadTransformer(Instrumentation instrumentation, Module helperModule) {
        this.instrumentation = Objects.requireNonNull(instrumentation);
        this.helperModule = Objects.requireNonNull(helperModule);
    }

    @Override public byte[] transform(Module module, ClassLoader loader, String name, Class<?> type,
            ProtectionDomain domain, byte[] bytes) {
        if (!LOADER.equals(name)) return null;
        try {
            if (Boolean.getBoolean("pclmoon.startup.forgeFastRead.disabled")) return null;
            boolean hashVerified = verifiedLoaderHash(bytes);
            ClassNode node = new ClassNode(Opcodes.ASM8);
            new ClassReader(bytes).accept(node, ClassReader.EXPAND_FRAMES);
            if (!name.equals(node.name)) return null;
            if (!hashVerified && !hasCloseHandler(node)) return null;
            boolean changed = false;
            for (MethodNode method : node.methods) {
                if ((method.access & (Opcodes.ACC_STATIC | Opcodes.ACC_ABSTRACT | Opcodes.ACC_NATIVE)) != 0) continue;
                if (method.name.equals("getClassBytes") && method.desc.equals(READ_DESC) && !alreadyHooked(method)) {
                    if (hashVerified || matchesGetClassBytesShape(method)) {
                        patchDirectRead(method);
                        changed = true;
                    }
                }
            }
            if (!changed) return null;
            configureModules(module);
            // Preserve original type merges; COMPUTE_FRAMES would load Forge/Mod classes recursively.
            ClassWriter writer = new ClassWriter(ClassWriter.COMPUTE_MAXS);
            node.accept(writer);
            byte[] result = writer.toByteArray();
            if (LOGGED.compareAndSet(false, true)) {
                try {
                    System.err.println("[pcl-moon-startup] verified Forge direct-read path enabled (hashVerified="
                        + hashVerified + ")");
                } catch (Throwable ignored) { /* Logging must not affect class loading. */ }
            }
            return result;
        } catch (Throwable ignored) { return null; } // Unsupported shapes/modules always retain original behavior.
    }

    @Override public byte[] transform(ClassLoader loader, String name, Class<?> type,
            ProtectionDomain domain, byte[] bytes) {
        return transform(type == null ? null : type.getModule(), loader, name, type, domain, bytes);
    }

    private static boolean alreadyHooked(MethodNode method) {
        for (AbstractInsnNode instruction : method.instructions) {
            if (instruction instanceof MethodInsnNode call && call.owner.equals(HELPER)) return true;
        }
        return false;
    }

    private static boolean verifiedLoaderHash(byte[] bytes) {
        try {
            String sha = java.util.HexFormat.of().formatHex(
                java.security.MessageDigest.getInstance("SHA-256").digest(bytes));
            return VERIFIED_LOADER_SHA256.contains(sha);
        } catch (java.security.NoSuchAlgorithmException unavailable) { return false; }
    }

    private static boolean hasCloseHandler(ClassNode node) {
        for (MethodNode method : node.methods) {
            if (method.name.equals("closeHandler") && method.desc.equals(CLOSE_HANDLER_DESC)
                    && (method.access & Opcodes.ACC_STATIC) != 0
                    && (method.access & Opcodes.ACC_PRIVATE) != 0) {
                return true;
            }
        }
        return false;
    }

    private static List<AbstractInsnNode> realInsns(InsnList instructions) {
        List<AbstractInsnNode> result = new ArrayList<>(instructions.size());
        for (AbstractInsnNode insn = instructions.getFirst(); insn != null; insn = insn.getNext()) {
            int type = insn.getType();
            if (type == AbstractInsnNode.LABEL || type == AbstractInsnNode.LINE || type == AbstractInsnNode.FRAME) continue;
            result.add(insn);
        }
        return result;
    }

    private static boolean matchesGetClassBytesShape(MethodNode method) {
        List<AbstractInsnNode> insns = realInsns(method.instructions);
        String[] expected = {
            "CALL:java/lang/String.replace(CC)Ljava/lang/String;",
            "INDY:makeConcatWithConstants(Ljava/lang/String;)Ljava/lang/String;",
            "CALL:java/util/Optional.of(Ljava/lang/Object;)Ljava/util/Optional;",
            "INDY:apply(Ljava/lang/String;)Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;",
            "CALL:cpw/mods/util/LambdaExceptionUtils.rethrowFunction(Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;)Ljava/util/function/Function;",
            "CALL:java/util/Optional.flatMap(Ljava/util/function/Function;)Ljava/util/Optional;",
            "CALL:" + LOADER + ".closeHandler" + CLOSE_HANDLER_DESC,
            "INDY:apply()Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;",
            "CALL:cpw/mods/util/LambdaExceptionUtils.rethrowFunction(Lcpw/mods/util/LambdaExceptionUtils$Function_WithExceptions;)Ljava/util/function/Function;",
            "CALL:java/util/stream/Stream.map(Ljava/util/function/Function;)Ljava/util/stream/Stream;",
            "CALL:java/util/stream/Stream.findFirst()Ljava/util/Optional;",
            "INDY:get()Ljava/util/function/Supplier;",
            "CALL:java/util/Optional.orElseGet(Ljava/util/function/Supplier;)Ljava/lang/Object;",
            "CALL:java/util/stream/Stream.close()V"
        };
        int stage = 0;
        for (AbstractInsnNode insn : insns) {
            if (insn instanceof FieldInsnNode) return false;
            if (insn instanceof MethodInsnNode call) {
                String sig = call.owner + "." + call.name + call.desc;
                if (!ALLOWED_READ_CALLS.contains(sig)) return false;
                if (stage < expected.length && expected[stage].equals("CALL:" + sig)) stage++;
            } else if (insn instanceof InvokeDynamicInsnNode indy) {
                String sig = "INDY:" + indy.name + indy.desc;
                if (stage >= expected.length || !expected[stage].equals(sig)) return false;
                if (!isExpectedReadIndy(stage, indy)) return false;
                stage++;
            }
        }
        return stage == expected.length;
    }

    private static boolean isExpectedReadIndy(int stage, InvokeDynamicInsnNode indy) {
        if (indy.bsmArgs == null) return false;
        return switch (stage) {
            case 1 -> indy.bsm != null
                && indy.bsm.getOwner().equals("java/lang/invoke/StringConcatFactory")
                && indy.bsmArgs.length >= 1
                && "\u0001.class".equals(indy.bsmArgs[0]);
            case 3 -> indy.bsmArgs.length >= 2
                && indy.bsmArgs[1] instanceof Handle h
                && h.getOwner().equals(LOADER)
                && h.getName().startsWith("lambda$getClassBytes$")
                && h.getDesc().equals("(Ljava/lang/String;Ljava/lang/module/ModuleReader;)Ljava/util/Optional;");
            case 7 -> indy.bsmArgs.length >= 2
                && indy.bsmArgs[1] instanceof Handle h
                && h.getOwner().equals("java/io/InputStream")
                && h.getName().equals("readAllBytes")
                && h.getDesc().equals("()[B");
            case 11 -> indy.bsmArgs.length >= 2
                && indy.bsmArgs[1] instanceof Handle h
                && h.getOwner().equals(LOADER)
                && h.getName().startsWith("lambda$getClassBytes$")
                && h.getDesc().equals("()[B");
            default -> false;
        };
    }

    private static void patchDirectRead(MethodNode method) {
        method.instructions.clear();
        method.tryCatchBlocks.clear();
        if (method.localVariables != null) method.localVariables.clear();
        if (method.visibleLocalVariableAnnotations != null) method.visibleLocalVariableAnnotations.clear();
        if (method.invisibleLocalVariableAnnotations != null) method.invisibleLocalVariableAnnotations.clear();
        method.instructions.add(new VarInsnNode(Opcodes.ALOAD, 1));
        method.instructions.add(new VarInsnNode(Opcodes.ALOAD, 2));
        method.instructions.add(new VarInsnNode(Opcodes.ALOAD, 3));
        method.instructions.add(new MethodInsnNode(Opcodes.INVOKESTATIC, HELPER, "read", READ_DESC, false));
        method.instructions.add(new InsnNode(Opcodes.ARETURN));
        method.maxLocals = 4;
        method.maxStack = 3;
    }

    private void configureModules(Module target) {
        if (target == null || target == helperModule) return;
        if (!target.canRead(helperModule)) {
            instrumentation.redefineModule(target, Set.of(helperModule), Map.of(), Map.of(), Set.of(), Map.of());
        }
        if (helperModule.isNamed() && !helperModule.isExported("pclmoon.startup", target)) {
            instrumentation.redefineModule(helperModule, Set.of(),
                    Map.of("pclmoon.startup", Set.of(target)), Map.of(), Set.of(), Map.of());
        }
    }
}
