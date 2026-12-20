function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No alive hosts found." : "Waiting for response..."};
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
                if(entry.error && entry.ip === undefined){
                    errors.push(entry.code ? `[${entry.code}] ${entry.error}` : entry.error);
                    continue;
                }
                rows.push({
                    "ip": {"plaintext": entry.ip || ""},
                    "mac": {"plaintext": entry.mac || ""},
                    "status": {"plaintext": entry.status || ""},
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
        return {"plaintext": task.completed ? "No alive hosts found." : "Waiting for response..."};
    }
    let tables = [{
        "headers": [
            {"plaintext": "ip", "type": "string"},
            {"plaintext": "mac", "type": "string"},
            {"plaintext": "status", "type": "string"},
            {"plaintext": "error", "type": "string", "fillWidth": true},
        ],
        "rows": rows,
        "title": "ARP Scan Results",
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
