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
// Output is grouped by declaring type so the result can be navigated rather than being one
// directory of tens of thousands of files.
//
// @category UnityClawer

import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.app.script.GhidraScript;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionIterator;

import java.io.BufferedWriter;
import java.io.File;
import java.io.FileWriter;
import java.io.PrintWriter;
import java.util.HashSet;
import java.util.Set;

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
        if (args.length < 1 || args.length > 2) {
            throw new IllegalArgumentException(
                "Expected: <output-directory> [managed-only | <owned-types-file>]");
        }

        boolean managedOnly = args.length == 2 && "managed-only".equals(args[1]);
        Set<String> ownedTypes = null;
        if (args.length == 2 && !managedOnly) {
            ownedTypes = new HashSet<>(java.nio.file.Files.readAllLines(java.nio.file.Paths.get(args[1])));
            ownedTypes.remove("");
            println("Restricting export to " + ownedTypes.size() + " application-declared types.");
        }

        File outputDirectory = new File(args[0]);
        if (!outputDirectory.exists() && !outputDirectory.mkdirs()) {
            throw new IllegalStateException("Could not create output directory: " + outputDirectory);
        }

        File indexFile = new File(outputDirectory, "functions.tsv");
        try (PrintWriter index = new PrintWriter(new BufferedWriter(new FileWriter(indexFile)))) {
            index.println("address\tname\tstatus\tfile");
            DecompInterface decompiler = new DecompInterface();
            decompiler.toggleCCode(true);
            decompiler.toggleSyntaxTree(true);
            if (!decompiler.openProgram(currentProgram)) {
                throw new IllegalStateException("Ghidra decompiler could not open the current program.");
            }

            try {
                FunctionIterator functions = currentProgram.getFunctionManager().getFunctions(true);
                long skipped = 0;
                while (functions.hasNext()) {
                    monitor.checkCancelled();
                    Function function = functions.next();
                    String address = function.getEntryPoint().toString();
                    String name = function.getName();
                    int separator = name.indexOf(IL2CPP_SEPARATOR);
                    if ((managedOnly || ownedTypes != null) && separator <= 0) {
                        skipped++;
                        continue;
                    }

                    if (ownedTypes != null && !isOwned(ownedTypes, name.substring(0, separator))) {
                        skipped++;
                        continue;
                    }

                    File directory = groupDirectory(outputDirectory, name);
                    if (!directory.exists() && !directory.mkdirs()) {
                        directory = outputDirectory;
                    }
                    String fileName = sanitize(name) + "_" + sanitize(address) + ".c";
                    File outputFile = new File(directory, fileName);

                    try {
                        DecompileResults results = decompiler.decompileFunction(function, 60, monitor);
                        if (results.decompileCompleted() && results.getDecompiledFunction() != null) {
                            try (PrintWriter writer = new PrintWriter(new BufferedWriter(new FileWriter(outputFile)))) {
                                writer.println("/* Function: " + name + " @ " + address + " */");
                                writer.println(results.getDecompiledFunction().getC());
                            }
                            index.println(address + "\t" + tsv(name) + "\tok\t"
                                + relative(outputDirectory, outputFile));
                        } else {
                            index.println(address + "\t" + tsv(name) + "\tfailed\t");
                        }
                    } catch (Exception exception) {
                        index.println(address + "\t" + tsv(name) + "\terror:" + tsv(exception.getMessage()) + "\t");
                    }
                }

                if (skipped > 0) {
                    println("Skipped " + skipped + " functions with no managed name.");
                }
            } finally {
                decompiler.dispose();
            }
        }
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
