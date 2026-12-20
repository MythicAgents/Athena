function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("\n").trim();
    if(!combined){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let lines = combined.split(/\r?\n/).map(l => l.trim()).filter(l => l.length > 0);
    let rows = [];
    let errors = [];
    for(let i = 0; i < lines.length; i++){
        try{
            let item = JSON.parse(lines[i]);
            if(item && typeof item === "object" && !Array.isArray(item)){
                if(item.event === undefined && item.error){
                    errors.push(item.code ? `[${item.code}] ${item.error}` : String(item.error));
                    continue;
                }
                rows.push({
                    "event": {"plaintext": item.event || ""},
                    "port": {"plaintext": item.port !== undefined && item.port !== null ? String(item.port) : ""},
                    "hash": {"plaintext": item.hash || ""},
                    "error": {"plaintext": item.error ? String(item.error) : ""},
                });
                continue;
            }
            errors.push(lines[i]);
        }catch(e){
            errors.push(lines[i]);
        }
    }
    if(rows.length === 0){
        return {"plaintext": errors.length > 0 ? errors.join("\n") : combined};
    }
    let tables = [{
        "headers": [
            {"plaintext": "event", "type": "string"},
            {"plaintext": "port", "type": "number"},
            {"plaintext": "hash", "type": "string", "fillWidth": true},
            {"plaintext": "error", "type": "string"},
        ],
        "rows": rows,
        "title": "NTLM Capture Events",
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
