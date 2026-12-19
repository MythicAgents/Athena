function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let meta = null;
    let errors = [];
    let outputChunks = [];
    let sawStreamChunk = false;
    let lines = responses.join("\n").split(/\r?\n/);
    for(let i = 0; i < lines.length; i++){
        let line = lines[i];
        let trimmed = line.trim();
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
                if(data.started !== undefined && data.command !== undefined){
                    meta = data;
                    continue;
                }
                if(data.text !== undefined){
                    sawStreamChunk = true;
                    outputChunks.push(String(data.text));
                    continue;
                }
            }
        }catch(e){
            // Raw streamed process output from ProcessSpawner
        }
        if(outputChunks.length > 0 && !outputChunks[outputChunks.length - 1].endsWith("\n")){
            outputChunks.push("\n");
        }
        outputChunks.push(line + "\n");
    }
    if(errors.length > 0 && outputChunks.length === 0 && !meta){
        return {"plaintext": errors.join("\n")};
    }
    let parts = [];
    if(meta){
        let status = meta.started ? "Started" : "Failed";
        let details = `${status}: ${meta.command}`;
        if(meta.spoofed_command){
            details += ` (spoofed: ${meta.spoofed_command})`;
        }
        if(meta.parent){
            details += ` [ppid=${meta.parent}]`;
        }
        if(meta.suspended){
            details += " [suspended]";
        }
        parts.push(details);
    }
    let streamed = outputChunks.join("");
    if(streamed.length > 0){
        parts.push(streamed.replace(/\n$/, ""));
    }
    if(errors.length > 0){
        parts.push(errors.join("\n"));
    }
    if(parts.length === 0 && sawStreamChunk){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    return {"plaintext": parts.length > 0 ? parts.join("\n") : responses.join("\n")};
}
