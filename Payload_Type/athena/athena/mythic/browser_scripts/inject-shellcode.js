function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let lines = [];
    let summary = null;
    let errors = [];
    let streamChunks = [];
    let sawStreamChunk = false;
    let rawOutput = [];
    let splitLines = responses.join("\n").split(/\r?\n/);
    for(let j = 0; j < splitLines.length; j++){
        let trimmed = splitLines[j].trim();
        if(!trimmed){
            continue;
        }
        try{
            let data = JSON.parse(trimmed);
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error){
                    errors.push(data.code ? `[${data.code}] ${data.error}` : String(data.error));
                    continue;
                }
                if(data.stage !== undefined){
                    lines.push(data.message || `[${data.stage}] PID ${data.pid ?? ""}`);
                    continue;
                }
                if(data.injected !== undefined){
                    summary = data;
                    continue;
                }
                if(data.text !== undefined){
                    sawStreamChunk = true;
                    streamChunks.push(String(data.text));
                    continue;
                }
            }
        }catch(e){
            // Streamed output from spawned target process
        }
        rawOutput.push(splitLines[j]);
    }
    let streamed = streamChunks.join("");
    if(errors.length > 0 && !summary && lines.length === 0 && rawOutput.length === 0 && streamed.length === 0){
        return {"plaintext": errors.join("\n")};
    }
    if(summary && rawOutput.length === 0 && lines.length === 0 && streamed.length === 0){
        let target = summary.pid ? `PID ${summary.pid}` : (summary.commandline || "");
        let tables = [{
            "headers": [
                {"plaintext": "target", "type": "string", "fillWidth": true},
                {"plaintext": "technique", "type": "string"},
                {"plaintext": "injected", "type": "string"},
            ],
            "rows": [{
                "target": {"plaintext": target},
                "technique": {"plaintext": summary.technique || String(summary.technique_id ?? "")},
                "injected": {"plaintext": String(Boolean(summary.injected))},
            }],
            "title": "Shellcode Injection",
        }];
        if(errors.length > 0){
            tables.push({
                "headers": [
                    {"plaintext": "error", "type": "string", "fillWidth": true},
                ],
                "rows": errors.map(function(err){
                    return {"error": {"plaintext": String(err)}};
                }),
                "title": "Errors",
            });
        }
        return {"table": tables};
    }
    let out = [];
    if(summary){
        let target = summary.pid ? `PID ${summary.pid}` : (summary.commandline || "target");
        let tech = summary.technique || String(summary.technique_id ?? "");
        out.push(`Injected into ${target} using ${tech}.`);
    }
    if(lines.length > 0){
        out.push(lines.join("\n"));
    }
    if(streamed.length > 0){
        out.push(streamed.replace(/\r?\n$/, ""));
    }
    if(rawOutput.length > 0){
        out.push(rawOutput.join("\n"));
    }
    if(errors.length > 0){
        out.push(errors.join("\n"));
    }
    if(out.length === 0 && sawStreamChunk){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    return {"plaintext": out.length > 0 ? out.join("\n") : responses.join("\n")};
}
