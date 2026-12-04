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
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

public class ApplyIl2CppMetadata extends GhidraScript {
    /**
     * The only analyzers libil2cpp needs; every other one is switched off.
     *
     * The rest exist to discover functions, names and types in an unknown binary, all of which
     * script.json states exactly, and several start a decompiler process per core to do it.
     * These few supply what the metadata does not: which jumps are really tail calls, where
     * the import thunks lead, and which globals the code refers to.
     */
    private static final Set<String> NEEDED_ANALYZERS = Set.of(
        "AARCH64 ELF PLT Thunks",
        "ARM Constant Reference Analyzer",
        "Basic Constant Reference Analyzer",
        "Non-Returning Functions - Known",
        "Shared Return Calls",
        "Subroutine References");

    /**
     * How often to report progress. The method pass runs into the hundreds of thousands and
     * takes long enough that silence is indistinguishable from a hang — which is exactly how
     * the earlier untyped runs failed, with hours spent and nothing said.
     */
    private static final int PROGRESS_INTERVAL = 25_000;

    /**
     * How many methods must end in a call to a function before it is taken not to return. The
     * runtime's throw helpers end tens of thousands each; a wrong guess would cut live code off.
     */
    private static final int NON_RETURNING_THRESHOLD = 5;

    private final List<Function> nonReturning = new ArrayList<>();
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
        disableUnneededAnalyzers();

        // Types first: a signature naming a struct Ghidra has never heard of cannot parse,
        // so the header is what decides whether field accesses come out named or as offsets.
        boolean typesAvailable = args.length == 2 && parseTypeHeader(new File(args[1]));

        markNonReturningFunctions(metadata);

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

        // Some throw helpers are managed methods, whose signature may have replaced the flag.
        for (Function function : nonReturning) {
            function.setNoReturn(true);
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

    /**
     * Finds the runtime's throw helpers, so that code stops at a call to one.
     *
     * Every null check ends in such a call, and it is the last instruction of its method. Unless
     * Ghidra knows the call never returns it reads on into whichever method comes next, and the
     * decompiled body is the method followed by its neighbours. A function that methods end by
     * calling cannot return, because there would be nothing to return to.
     */
    private void markNonReturningFunctions(File metadata) throws Exception {
        if (!"AARCH64".equals(currentProgram.getLanguage().getProcessor().toString())) {
            println("Throw helpers are only recognised on arm64; methods may run into their neighbours.");
            return;
        }

        Map<Address, Integer> finalCalls = new HashMap<>();
        try (JsonReader reader = new JsonReader(new BufferedReader(new FileReader(metadata), 1024 * 1024))) {
            reader.beginObject();
            while (reader.hasNext()) {
                if (!"Addresses".equals(reader.nextName())) {
                    reader.skipValue();
                    continue;
                }
                reader.beginArray();
                while (reader.hasNext()) {
                    monitor.checkCancelled();
                    Address call = currentProgram.getImageBase().add(reader.nextLong()).subtract(4);
                    if (!currentProgram.getMemory().contains(call)) {
                        continue;
                    }
                    int instruction = currentProgram.getMemory().getInt(call);
                    if (instruction >>> 26 == 0x25) {
                        // BL: a signed 26-bit word offset from the instruction itself.
                        finalCalls.merge(call.add((long) (instruction << 6 >> 6) * 4), 1, Integer::sum);
                    }
                }
                reader.endArray();
            }
            reader.endObject();
        }

        for (Map.Entry<Address, Integer> entry : finalCalls.entrySet()) {
            if (entry.getValue() >= NON_RETURNING_THRESHOLD) {
                seedFunction(entry.getKey());
                Function function = getFunctionAt(entry.getKey());
                if (function != null) {
                    function.setNoReturn(true);
                    nonReturning.add(function);
                }
            }
        }
        println("Marked " + nonReturning.size() + " functions as never returning.");
    }

    private void disableUnneededAnalyzers() {
        int disabled = 0;
        for (String option : getCurrentAnalysisOptionsAndValues(currentProgram).keySet()) {
            // A dotted name is a setting of an analyzer rather than its on/off switch.
            if (!option.contains(".") && !NEEDED_ANALYZERS.contains(option)) {
                setAnalysisOption(currentProgram, option, "false");
                disabled++;
            }
        }
        println("Disabled " + disabled + " analyzers the metadata makes redundant.");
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
