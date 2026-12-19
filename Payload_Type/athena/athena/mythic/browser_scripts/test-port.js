function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let lines = responses.join("\n").split(/\r?\n/);
    let rows = [];
    let errors = [];
    let rawLines = [];
    for(let i = 0; i < lines.length; i++){
        let line = lines[i].trim();
        if(!line){
            continue;
        }
        try{
            let entry = JSON.parse(line);
            if(entry && typeof entry === "object" && !Array.isArray(entry)){
                if(entry.error && entry.host === undefined){
                    errors.push(entry.code ? `[${entry.code}] ${entry.error}` : entry.error);
                    continue;
                }
                rows.push({
                    "host": {"plaintext": entry.host || ""},
                    "port": {"plaintext": entry.port !== undefined && entry.port !== null ? String(entry.port) : ""},
                    "state": {"plaintext": entry.open ? "open" : "closed"},
                    "open": {"plaintext": String(Boolean(entry.open))},
                    "error": {"plaintext": entry.error || ""},
                });
            }else{
                rawLines.push(line);
            }
        }catch(e){
            rawLines.push(line);
        }
    }
    if(rows.length === 0){
        let all = errors.concat(rawLines);
        if(all.length > 0){
            return {"plaintext": all.join("\n")};
        }
        return {"plaintext": task.completed ? "No port scan results." : "Waiting for response..."};
    }
    let tables = [{
        "headers": [
            {"plaintext": "host", "type": "string"},
            {"plaintext": "port", "type": "number"},
            {"plaintext": "state", "type": "string"},
            {"plaintext": "open", "type": "string"},
            {"plaintext": "error", "type": "string", "fillWidth": true},
        ],
        "rows": rows,
        "title": "Port Scan Results",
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
    if(rawLines.length > 0){
        tables.push({
            "headers": [
                {"plaintext": "message", "type": "string", "fillWidth": true},
            ],
            "rows": rawLines.map(function(msg){
                return {"message": {"plaintext": String(msg)}};
            }),
            "title": "Messages",
        });
    }
    return {"table": tables};
}
