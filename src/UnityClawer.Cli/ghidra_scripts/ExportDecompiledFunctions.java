// Exports the functions Ghidra can decompile. One bad function must not stop the run.
//
// With IL2CPP metadata applied, Ghidra knows about a quarter of a million functions in
// libil2cpp. Decompiling one of them, against a type archive holding every type in the game,
// was measured at roughly two seconds — so exporting all of them would take on the order of a
// hundred hours and is not a thing anyone can wait for.
//
// The second argument is therefore a file listing the types the application itself declares,
// one per line, and only their methods are exported. That is the code a reader came for; the
// rest is the .NET class library and the middleware, which are better read from their own
// sources than from a decompilation. Passing "managed-only" instead keeps every method the
// metadata named, which is only worth doing on a small binary.
//
// "kuna:<executable>" decompiles a second time with kuna, a port of Ghidra's decompiler that
// structures control flow better, into "<output-directory>-kuna": only the functions Ghidra
// left with a goto or could not decompile, the only ones where kuna's body can be chosen.
//
// Output is grouped by declaring type so the result can be navigated rather than being one
// directory of tens of thousands of files.
//
// @category UnityClawer

import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileProcessFactory;
import ghidra.app.decompiler.DecompileResults;
import ghidra.app.plugin.core.analysis.AutoAnalysisManager;
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.lang.Register;
import ghidra.program.model.listing.FlowOverride;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionIterator;
import ghidra.program.model.listing.Instruction;

import java.io.BufferedWriter;
import java.io.File;
import java.io.FileWriter;
import java.io.PrintWriter;
import java.lang.reflect.Field;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.atomic.AtomicLong;
import java.util.regex.Pattern;

public class ExportDecompiledFunctions extends GhidraScript {
    /**
     * Separates the declaring type from the method in an IL2CPP symbol, as
     * {@code _BaseCode.CardMover$$FakeCardIllusion}. Its absence is what marks a function as
     * something other than a managed method.
     */
    private static final String IL2CPP_SEPARATOR = "$$";

    @Override
    protected void run() throws Exception {
        String[] args = getScriptArgs();
        if (args.length < 1 || args.length > 4) {
            throw new IllegalArgumentException(
                "Expected: <output-directory> [managed-only | <owned-types-file>] [workers:N] [kuna:<executable>]");
        }

        boolean managedOnly = args.length >= 2 && "managed-only".equals(args[1]);
        Set<String> ownedTypes = null;
        if (args.length >= 2 && !managedOnly) {
            ownedTypes = new HashSet<>(java.nio.file.Files.readAllLines(java.nio.file.Paths.get(args[1])));
            ownedTypes.remove("");
            println("Restricting export to " + ownedTypes.size() + " application-declared types.");
        }

        List<Function> selected = new ArrayList<>();
        long skipped = 0;
        long tailCalls = 0;
        // Marking a jump would otherwise queue the code around it for analysis before the save.
        AutoAnalysisManager.getAnalysisManager(currentProgram).setIgnoreChanges(true);
        FunctionIterator functions = currentProgram.getFunctionManager().getFunctions(true);
        while (functions.hasNext()) {
            monitor.checkCancelled();
            Function function = functions.next();
            String name = function.getName();
            int separator = name.indexOf(IL2CPP_SEPARATOR);
            if ((managedOnly || ownedTypes != null) && separator <= 0
                || ownedTypes != null && !isOwned(ownedTypes, name.substring(0, separator))) {
                skipped++;
                continue;
            }
            selected.add(function);
            tailCalls += markTailCalls(function);
        }
        println("Selected " + selected.size() + " functions, " + skipped + " outside the application; marked "
            + tailCalls + " tail calls.");

        int workers = workerCount(args);
        export(selected, new File(args[0]), workers);

        String kuna = option(args, "kuna:");
        if (kuna != null) {
            // Ghidra offers no setting for its decompiler; this field is where it keeps the path,
            // and it is the one kuna's own extension sets.
            Field executable = DecompileProcessFactory.class.getDeclaredField("exepath");
            executable.setAccessible(true);
            Object original = executable.get(null);
            executable.set(null, kuna);
            try {
                List<Function> jumping = needingKuna(selected, new File(args[0]));
                println("Decompiling again with kuna the " + jumping.size() + " functions Ghidra left with goto or failed.");
                export(jumping, new File(args[0] + "-kuna"), workers);
            } finally {
                executable.set(null, original);
            }
        }
    }

    private void export(List<Function> functions, File outputDirectory, int workers) throws Exception {
        if (!outputDirectory.exists() && !outputDirectory.mkdirs()) {
            throw new IllegalStateException("Could not create output directory: " + outputDirectory);
        }

        File indexFile = new File(outputDirectory, "functions.tsv");
        List<Function> selected = new ArrayList<>();
        List<String> lines = Collections.synchronizedList(new ArrayList<>());
        long reused = 0;
        for (Function function : functions) {
            // A file already written by an earlier, interrupted run is kept: decompiling the
            // game's methods takes hours, and a timeout should not cost the part that finished.
            File outputFile = outputFile(outputDirectory, function);
            if (outputFile.exists()) {
                reused++;
                lines.add(indexLine(function, "ok", relative(outputDirectory, outputFile)));
                continue;
            }
            selected.add(function);
        }

        println("Decompiling " + selected.size() + " functions on " + workers + " workers ("
            + reused + " already exported).");

        // One decompiler per worker, the same arrangement Ghidra's ParallelDecompiler uses; the
        // count is explicit because each decompiler process holds the whole type archive.
        ExecutorService pool = Executors.newFixedThreadPool(workers);
        ThreadLocal<DecompInterface> decompilers = new ThreadLocal<>();
        List<DecompInterface> opened = Collections.synchronizedList(new ArrayList<>());
        AtomicLong done = new AtomicLong();
        long startedAt = System.currentTimeMillis();
        try {
            List<Future<?>> futures = new ArrayList<>();
            for (Function function : selected) {
                futures.add(pool.submit(() -> {
                    if (monitor.isCancelled()) {
                        return;
                    }
                    DecompInterface decompiler = decompilers.get();
                    if (decompiler == null) {
                        decompiler = new DecompInterface();
                        decompiler.toggleCCode(true);
                        decompiler.toggleSyntaxTree(true);
                        decompiler.openProgram(currentProgram);
                        decompilers.set(decompiler);
                        opened.add(decompiler);
                    }
                    lines.add(decompileOne(decompiler, function, outputDirectory));
                    long count = done.incrementAndGet();
                    if (count % 500 == 0) {
                        long seconds = Math.max(1, (System.currentTimeMillis() - startedAt) / 1000);
                        println("  ... " + count + "/" + selected.size() + " decompiled, " + seconds + "s elapsed.");
                    }
                }));
            }
            for (Future<?> future : futures) {
                future.get();
            }
        } finally {
            pool.shutdownNow();
            for (DecompInterface decompiler : opened) {
                decompiler.dispose();
            }
        }

        try (PrintWriter index = new PrintWriter(new BufferedWriter(new FileWriter(indexFile)))) {
            index.println("address\tname\tstatus\tfile");
            synchronized (lines) {
                for (String line : lines) {
                    index.println(line);
                }
            }
        }
    }

    /**
     * kuna's body is only taken where it jumps less than Ghidra's, so a function Ghidra wrote
     * without a goto gains nothing from a second decompilation.
     */
    private static List<Function> needingKuna(List<Function> functions, File ghidraDirectory) throws Exception {
        Pattern jump = Pattern.compile("\\bgoto\\b");
        List<Function> result = new ArrayList<>();
        for (Function function : functions) {
            File file = outputFile(ghidraDirectory, function);
            if (!file.exists() || jump.matcher(Files.readString(file.toPath())).find()) {
                result.add(function);
            }
        }
        return result;
    }

    /**
     * Marks the jumps that end a method by calling another one.
     *
     * Left as jumps, a direct one makes Ghidra write the other method's body here, and one
     * through a virtual method table makes kuna spend seconds looking for a switch.
     */
    private int markTailCalls(Function function) {
        int marked = 0;
        for (Instruction jump : currentProgram.getListing().getInstructions(function.getBody(), true)) {
            String mnemonic = jump.getMnemonicString();
            if ("b".equals(mnemonic) && jumpsToAnotherFunction(function, jump)
                || "br".equals(mnemonic) && jumpsToLoadedAddress(function, jump)) {
                jump.setFlowOverride(FlowOverride.CALL_RETURN);
                marked++;
            }
        }
        return marked;
    }

    private boolean jumpsToAnotherFunction(Function function, Instruction jump) {
        Address[] targets = jump.getFlows();
        return targets.length == 1
            && !targets[0].equals(function.getEntryPoint())
            && currentProgram.getFunctionManager().getFunctionAt(targets[0]) != null;
    }

    /** A virtual call loads its target straight from a field; a switch computes it. */
    private static boolean jumpsToLoadedAddress(Function function, Instruction jump) {
        Register target = jump.getRegister(0);
        Instruction previous = jump.getPrevious();
        for (int i = 0; i < 24 && previous != null && target != null
                && function.getBody().contains(previous.getAddress()); i++, previous = previous.getPrevious()) {
            if (!Arrays.asList(previous.getResultObjects()).contains(target)) {
                continue;
            }
            long registers = Arrays.stream(previous.getOpObjects(previous.getNumOperands() - 1))
                .filter(operand -> operand instanceof Register).count();
            String mnemonic = previous.getMnemonicString();
            return registers == 1 && (mnemonic.equals("ldr") || mnemonic.equals("ldp"));
        }
        return false;
    }

    /** Decompiles one function to its file, written whole or not at all. Never throws. */
    private String decompileOne(DecompInterface decompiler, Function function, File outputDirectory) {
        File outputFile = outputFile(outputDirectory, function);
        try {
            DecompileResults results = decompiler.decompileFunction(function, 60, monitor);
            if (!results.decompileCompleted() || results.getDecompiledFunction() == null) {
                return indexLine(function, "failed", "");
            }

            File directory = outputFile.getParentFile();
            if (!directory.exists()) {
                directory.mkdirs();
            }
            File temporary = new File(directory, outputFile.getName() + ".tmp");
            try (PrintWriter writer = new PrintWriter(new BufferedWriter(new FileWriter(temporary)))) {
                writer.println("/* Function: " + function.getName() + " @ " + function.getEntryPoint() + " */");
                writer.println(results.getDecompiledFunction().getC());
            }
            Files.move(temporary.toPath(), outputFile.toPath(), StandardCopyOption.REPLACE_EXISTING);
            return indexLine(function, "ok", relative(outputDirectory, outputFile));
        } catch (Exception exception) {
            return indexLine(function, "error:" + tsv(exception.getMessage()), "");
        }
    }

    private static File outputFile(File outputDirectory, Function function) {
        String name = function.getName();
        String fileName = sanitize(name) + "_" + sanitize(function.getEntryPoint().toString()) + ".c";
        return new File(groupDirectory(outputDirectory, name), fileName);
    }

    private static String indexLine(Function function, String status, String file) {
        return function.getEntryPoint() + "\t" + tsv(function.getName()) + "\t" + status + "\t" + file;
    }

    private static String option(String[] args, String prefix) {
        return Arrays.stream(args).skip(2).filter(arg -> arg.startsWith(prefix))
            .map(arg -> arg.substring(prefix.length())).findFirst().orElse(null);
    }

    /** "workers:N"; otherwise half the cores, at most four. */
    private static int workerCount(String[] args) {
        String workers = option(args, "workers:");
        if (workers != null) {
            return Math.max(1, Integer.parseInt(workers));
        }
        return Math.max(1, Math.min(4, Runtime.getRuntime().availableProcessors() / 2));
    }

    /**
     * Whether a declaring type belongs to the application.
     *
     * A nested type is spelled with its outer types in front, so the enclosing names are
     * checked too: a compiler-generated closure inside an application class is application
     * code even though its own full name never appears in the list.
     */
    private static boolean isOwned(Set<String> owned, String declaringType) {
        if (owned.contains(declaringType)) {
            return true;
        }
        for (int dot = declaringType.indexOf('.'); dot > 0; dot = declaringType.indexOf('.', dot + 1)) {
            if (owned.contains(declaringType.substring(0, dot))) {
                return true;
            }
        }
        return false;
    }

    /**
     * Files a method under its declaring type, mirroring how the recovered C# is laid out.
     */
    private static File groupDirectory(File root, String name) {
        int separator = name.indexOf(IL2CPP_SEPARATOR);
        if (separator <= 0) {
            return new File(root, "_native");
        }

        // Nested and generic types carry the whole chain in the symbol, which is what keeps
        // two same-named methods on different types out of the same file.
        return new File(root, sanitize(name.substring(0, separator)));
    }

    private static String relative(File root, File file) {
        return root.toPath().relativize(file.toPath()).toString().replace('\\', '/');
    }

    private static String sanitize(String value) {
        String result = value.replaceAll("[^A-Za-z0-9._-]", "_");
        if (result.length() > 100) {
            result = result.substring(0, 100);
        }
        return result.length() == 0 ? "unnamed" : result;
    }

    private static String tsv(String value) {
        return value == null ? "" : value.replace('\t', ' ').replace('\r', ' ').replace('\n', ' ');
    }
}
