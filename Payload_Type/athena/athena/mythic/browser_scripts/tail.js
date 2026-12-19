function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let rawJoined = responses.join("\n").trim();
    if(!rawJoined){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }

    // Try single JSON document first (one-shot mode or single error)
    try{
        let single = JSON.parse(rawJoined);
        if(single && typeof single === "object" && !Array.isArray(single)){
            if(single.error){
                return {"plaintext": single.code ? `[${single.code}] ${single.error}` : single.error};
            }
            if(Array.isArray(single.lines)){
                return {"plaintext": single.lines.join("\n")};
            }
            if(single.line !== undefined){
                return {"plaintext": String(single.line)};
            }
        }
    }catch(e){
        // Fall through to NDJSON parsing
    }

    // Parse NDJSON watch lines
    let outputLines = [];
    let rawLines = rawJoined.split(/\r?\n/);
    for(let i = 0; i < rawLines.length; i++){
        let rawLine = rawLines[i].trim();
        if(!rawLine){
            continue;
        }
        try{
            let record = JSON.parse(rawLine);
            if(record && typeof record === "object" && !Array.isArray(record)){
                if(record.error){
                    outputLines.push(record.code ? `[${record.code}] ${record.error}` : record.error);
                }else if(Array.isArray(record.lines)){
                    for(let j = 0; j < record.lines.length; j++){
                        outputLines.push(String(record.lines[j]));
                    }
                }else if(record.line !== undefined){
                    outputLines.push(String(record.line));
                }else{
                    outputLines.push(rawLine);
                }
            }else{
                outputLines.push(rawLine);
            }
        }catch(e){
            outputLines.push(rawLine);
        }
    }

    return {"plaintext": outputLines.join("\n")};
}
