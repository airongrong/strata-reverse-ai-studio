// Module 11: Tools/ExportFunctions.java
// Ghidra Headless read-only static export script producing JSONL conforming to contracts.md.
// Usage: analyzeHeadless <projectDir> <projectName> -import <binary> -postScript ExportFunctions.java <output.jsonl>

import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionIterator;

import java.io.BufferedWriter;
import java.io.FileOutputStream;
import java.io.OutputStreamWriter;
import java.nio.charset.StandardCharsets;
import java.util.Set;

public class ExportFunctions extends GhidraScript {

    @Override
    public void run() throws Exception {
        String[] args = getScriptArgs();
        if (args.length < 1) {
            printerr("ExportFunctions.java requires an output .jsonl path argument.");
            return;
        }
        String outputPath = args[0];
        String moduleName = currentProgram.getName();
        String arch = currentProgram.getLanguage().getProcessor().toString();
        Address imageBase = currentProgram.getImageBase();

        DecompInterface decomp = new DecompInterface();
        decomp.openProgram(currentProgram);

        try (BufferedWriter writer = new BufferedWriter(
                new OutputStreamWriter(new FileOutputStream(outputPath), StandardCharsets.UTF_8))) {

            FunctionIterator funcs = currentProgram.getFunctionManager().getFunctions(true);
            while (funcs.hasNext() && !monitor.isCancelled()) {
                Function fn = funcs.next();
                long rva = fn.getEntryPoint().subtract(imageBase);
                String rvaHex = String.format("0x%x", rva);
                String signature = fn.getPrototypeString(false, false);

                DecompileResults res = decomp.decompileFunction(fn, 30, monitor);
                String code = (res != null && res.decompileCompleted() && res.getDecompiledFunction() != null)
                        ? res.getDecompiledFunction().getC()
                        : "";

                StringBuilder json = new StringBuilder();
                json.append("{\"schema\":1");
                json.append(",\"module\":\"").append(escape(moduleName)).append("\"");
                json.append(",\"arch\":\"").append(escape(arch)).append("\"");
                json.append(",\"rva\":\"").append(rvaHex).append("\"");
                json.append(",\"name\":\"").append(escape(fn.getName())).append("\"");
                json.append(",\"signature\":\"").append(escape(signature)).append("\"");
                json.append(",\"lines\":[");

                String[] lines = code.replace("\r\n", "\n").split("\n");
                for (int i = 0; i < lines.length; i++) {
                    if (i > 0) json.append(",");
                    json.append("{\"line\":").append(i + 1)
                        .append(",\"text\":\"").append(escape(lines[i])).append("\"}");
                }
                json.append("],\"calls\":[");

                Set<Function> callees = fn.getCalledFunctions(monitor);
                int idx = 0;
                for (Function callee : callees) {
                    if (idx++ > 0) json.append(",");
                    long cRva = callee.getEntryPoint().subtract(imageBase);
                    json.append("\"").append(String.format("0x%x", cRva)).append("\"");
                }
                json.append("]}");
                writer.write(json.toString());
                writer.newLine();
            }
        } finally {
            decomp.dispose();
        }
    }

    private static String escape(String s) {
        if (s == null) return "";
        return s.replace("\\", "\\\\")
                .replace("\"", "\\\"")
                .replace("\n", "\\n")
                .replace("\r", "\\r")
                .replace("\t", "\\t");
    }
}