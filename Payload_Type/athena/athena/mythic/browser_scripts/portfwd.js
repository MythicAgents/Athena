function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let lines = responses.join("\n").split(/\r?\n/);
    let rows = [];
    let errors = [];
    let rawChunks = [];
    for(let i = 0; i < lines.length; i++){
        let line = lines[i].trim();
        if(!line){
            continue;
        }
        try{
            let data = JSON.parse(line);
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error && data.action === undefined){
                    errors.push(data.code ? `[${data.code}] ${data.error}` : String(data.error));
                    continue;
                }
                rows.push({
                    "action": {"plaintext": data.action || ""},
                    "running": {"plaintext": data.running !== undefined ? String(Boolean(data.running)) : ""},
                    "port": {"plaintext": data.port !== undefined && data.port !== null ? String(data.port) : ""},
                    "destination": {"plaintext": data.destination || ""},
                    "resolved_ip": {"plaintext": data.resolved_ip || ""},
                });
            }else{
                rawChunks.push(line);
            }
        }catch(e){
            rawChunks.push(line);
        }
    }
    if(rows.length === 0){
        let all = errors.concat(rawChunks);
        if(all.length > 0){
            return {"plaintext": all.join("\n")};
        }
        return {"plaintext": responses.join("\n").trim()};
    }
    let tables = [{
        "headers": [
            {"plaintext": "action", "type": "string"},
            {"plaintext": "running", "type": "string"},
            {"plaintext": "port", "type": "number"},
            {"plaintext": "destination", "type": "string", "fillWidth": true},
            {"plaintext": "resolved_ip", "type": "string"},
        ],
        "rows": rows,
        "title": "Port Forward",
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
    if(rawChunks.length > 0){
        tables.push({
            "headers": [
                {"plaintext": "message", "type": "string", "fillWidth": true},
            ],
            "rows": rawChunks.map(function(msg){
                return {"message": {"plaintext": String(msg)}};
            }),
            "title": "Messages",
        });
    }
    return {"table": tables};
}
