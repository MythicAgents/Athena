function(task, responses){
    const title = "Farmer Events";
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
    let text = value => value !== undefined && value !== null ? String(value) : "";
    for(let i = 0; i < lines.length; i++){
        try{
            let item = JSON.parse(lines[i]);
            if(item && typeof item === "object" && !Array.isArray(item)){
                if(item.event === undefined && item.error){
                    errors.push(item.code ? `[${item.code}] ${item.error}` : String(item.error));
                    continue;
                }
                rows.push({
                    "event": {"plaintext": text(item.event)},
                    "source": {"plaintext": text(item.source)},
                    "user": {"plaintext": text(item.user)},
                    "realm": {"plaintext": text(item.realm)},
                    "hash": {"plaintext": item.hash || text(item.password), "fillWidth": true},
                    "challenge": {"plaintext": text(item.challenge)},
                    "client_challenge": {"plaintext": text(item.client_challenge)},
                    "timestamp": {"plaintext": text(item.timestamp)},
                    "port": {"plaintext": text(item.port)},
                    "error": {"plaintext": text(item.error)},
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
            {"plaintext": "source", "type": "string"},
            {"plaintext": "user", "type": "string"},
            {"plaintext": "realm", "type": "string"},
            {"plaintext": "hash", "type": "string", "fillWidth": true},
            {"plaintext": "challenge", "type": "string"},
            {"plaintext": "client_challenge", "type": "string"},
            {"plaintext": "timestamp", "type": "string"},
            {"plaintext": "port", "type": "number"},
            {"plaintext": "error", "type": "string"},
        ],
        "rows": rows,
        "title": title,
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
