// Types and names a stripped libil2cpp from the metadata Il2CppDumper recovered.
//
// Runs before auto-analysis so the signatures it applies are what analysis propagates.
// Everything it does is a lookup in the game's own metadata rather than an inference from
// machine code, which is why the result can be trusted where a guess could not.
//
// @category UnityClawer

import com.google.gson.stream.JsonReader;
import ghidra.app.cmd.function.ApplyFunctionSignatureCmd;
import ghidra.app.cmd.function.FunctionRenameOption;
import ghidra.app.script.GhidraScript;
import ghidra.app.services.DataTypeManagerService;
import ghidra.app.util.cparser.C.CParserUtils;
import ghidra.program.model.address.Address;
import ghidra.program.model.data.DataTypeConflictHandler;
import ghidra.program.model.data.FunctionDefinitionDataType;
import ghidra.program.model.listing.Function;
import ghidra.program.model.symbol.SourceType;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileReader;
import java.util.Map;

public class ApplyIl2CppMetadata extends GhidraScript {
    /**
     * Analyzers that cost hours on libil2cpp and cannot tell us anything the metadata has not
     * already stated exactly.
     *
     * The GCC exception handler pass walks unwind tables that a Unity build strips, and on a
     * hundred-megabyte library it logs a disassembly failure per address until the log is
     * larger than the binary. Discovered non-returning functions is a documented cause of
     * headless runs that never terminate. The aggressive instruction finder guesses where
     * code starts, which is redundant when every method entry point arrives in script.json.
     */
    private static final String[] WASTEFUL_ANALYZERS = {
        "GCC Exception Handlers",
        "Non-Returning Functions - Discovered",
        "Aggressive Instruction Finder",
    };

    /**
     * How often to report progress. The method pass runs into the hundreds of thousands and
     * takes long enough that silence is indistinguishable from a hang — which is exactly how
     * the earlier untyped runs failed, with hours spent and nothing said.
     */
    private static final int PROGRESS_INTERVAL = 25_000;

    private long namedMethods;
    private long seededFunctions;
    private long signaturesApplied;
    private long signaturesUnparsed;
    private long failures;
    private long methodsSeen;
    private long startedAt;

    @Override
    protected void run() throws Exception {
        String[] args = getScriptArgs();
        if (args.length < 1 || args.length > 2) {
            throw new IllegalArgumentException(
                "Expected: <script.json> [il2cpp_ghidra.h]");
        }

        File metadata = new File(args[0]);
        if (!metadata.isFile()) {
            throw new IllegalArgumentException("Il2CppDumper metadata was not found: " + metadata);
        }

        startedAt = System.currentTimeMillis();
        disableWastefulAnalyzers();

        // Types first: a signature naming a struct Ghidra has never heard of cannot parse,
        // so the header is what decides whether field accesses come out named or as offsets.
        boolean typesAvailable = args.length == 2 && parseTypeHeader(new File(args[1]));

        try (JsonReader reader = new JsonReader(new BufferedReader(new FileReader(metadata), 1024 * 1024))) {
            reader.beginObject();
            while (reader.hasNext()) {
                monitor.checkCancelled();
                String section = reader.nextName();
                if ("ScriptMethod".equals(section)) {
                    readMethods(reader, typesAvailable);
                } else if ("Addresses".equals(section)) {
                    readAddresses(reader);
                } else {
                    reader.skipValue();
                }
            }
            reader.endObject();
        }

        println("IL2CPP metadata applied: " + namedMethods + " named methods, "
            + seededFunctions + " functions seeded, "
            + signaturesApplied + " signatures applied, "
            + signaturesUnparsed + " signatures unparsed, "
            + failures + " failures.");
        if (!typesAvailable) {
            println("IL2CPP types were NOT loaded; field accesses will decompile as raw offsets.");
        }
    }

    private void disableWastefulAnalyzers() {
        Map<String, String> options = getCurrentAnalysisOptionsAndValues(currentProgram);
        for (String analyzer : WASTEFUL_ANALYZERS) {
            if (options.containsKey(analyzer)) {
                setAnalysisOption(currentProgram, analyzer, "false");
                println("Disabled analyzer: " + analyzer);
            } else {
                // Ghidra renamed or dropped it. Say so rather than leaving the caller to
                // wonder why the run is still slow.
                println("Analyzer not present, nothing disabled: " + analyzer);
            }
        }
    }

    /**
     * Parses the IL2CPP struct layouts into the program so field offsets resolve to names.
     *
     * A failure here is reported and swallowed: names and signatures are still worth having,
     * and losing them too would leave the run with nothing.
     */
    private boolean parseTypeHeader(File header) {
        if (!header.isFile()) {
            println("IL2CPP type header was not found: " + header);
            return false;
        }

        println("Parsing IL2CPP types from " + header + " (" + (header.length() >> 20) + " MiB)...");
        long start = System.currentTimeMillis();
        try {
            CParserUtils.parseHeaderFiles(
                null,
                new String[] { header.getAbsolutePath() },
                new String[0],
                currentProgram.getDataTypeManager(),
                monitor);
            println("IL2CPP types parsed in " + ((System.currentTimeMillis() - start) / 1000) + "s.");
            return true;
        } catch (Exception exception) {
            println("IL2CPP type parsing failed, continuing without types: " + exception);
            return false;
        }
    }

    private void readMethods(JsonReader reader, boolean typesAvailable) throws Exception {
        reader.beginArray();
        while (reader.hasNext()) {
            monitor.checkCancelled();
            long offset = -1;
            String name = null;
            String signature = null;
            reader.beginObject();
            while (reader.hasNext()) {
                String property = reader.nextName();
                if ("Address".equals(property)) {
                    offset = reader.nextLong();
                } else if ("Name".equals(property)) {
                    name = reader.nextString();
                } else if ("Signature".equals(property)) {
                    signature = reader.nextString();
                } else {
                    reader.skipValue();
                }
            }
            reader.endObject();

            if (++methodsSeen % PROGRESS_INTERVAL == 0) {
                println("  ... " + methodsSeen + " methods, " + signaturesApplied + " signatures applied, "
                    + ((System.currentTimeMillis() - startedAt) / 1000) + "s elapsed.");
            }

            if (offset <= 0) {
                continue;
            }

            Address address = currentProgram.getImageBase().add(offset);
            seedFunction(address);
            if (name != null && !name.isBlank()) {
                try {
                    createLabel(address, sanitize(name), true, SourceType.USER_DEFINED);
                    // The plate comment keeps the original spelling, because sanitising for
                    // a symbol drops the generic arguments that tell two overloads apart.
                    setPlateComment(address, name);
                    namedMethods++;
                } catch (Exception exception) {
                    failures++;
                }
            }

            if (typesAvailable && signature != null) {
                applySignature(address, name, signature);
            }
        }
        reader.endArray();
    }

    private void applySignature(Address address, String name, String signature) {
        // Il2CppDumper writes these as declarations; the parser wants an unterminated one.
        String declaration = signature.endsWith(";")
            ? signature.substring(0, signature.length() - 1)
            : signature;

        FunctionDefinitionDataType definition;
        try {
            definition = CParserUtils.parseSignature((DataTypeManagerService) null, currentProgram, declaration, false);
        } catch (Exception exception) {
            signaturesUnparsed++;
            return;
        }

        if (definition == null) {
            signaturesUnparsed++;
            return;
        }

        try {
            if (name != null && !name.isBlank()) {
                definition.setName(sanitize(name));
            }
            // RENAME_IF_DEFAULT fixes functions Ghidra auto-named FUN_xxx while leaving the
            // label applied above in place, so the metadata name wins either way.
            new ApplyFunctionSignatureCmd(
                    address,
                    definition,
                    SourceType.USER_DEFINED,
                    false,
                    false,
                    DataTypeConflictHandler.DEFAULT_HANDLER,
                    FunctionRenameOption.RENAME_IF_DEFAULT)
                .applyTo(currentProgram, monitor);
            signaturesApplied++;
        } catch (Exception exception) {
            failures++;
        }
    }

    private void readAddresses(JsonReader reader) throws Exception {
        reader.beginArray();
        while (reader.hasNext()) {
            monitor.checkCancelled();
            long offset = reader.nextLong();
            if (offset > 0) {
                seedFunction(currentProgram.getImageBase().add(offset));
            }
        }
        reader.endArray();
    }

    private void seedFunction(Address address) {
        try {
            Function existing = getFunctionAt(address);
            if (existing != null) {
                return;
            }
            disassemble(address);
            if (getFunctionAt(address) == null) {
                createFunction(address, null);
            }
            if (getFunctionAt(address) != null) {
                seededFunctions++;
            }
        } catch (Exception exception) {
            failures++;
        }
    }

    private static String sanitize(String value) {
        String result = value.replaceAll("[^A-Za-z0-9_.$]", "_");
        if (result.length() > 240) {
            result = result.substring(0, 240);
        }
        return result.isBlank() ? "unnamed_il2cpp_method" : result;
    }
}
