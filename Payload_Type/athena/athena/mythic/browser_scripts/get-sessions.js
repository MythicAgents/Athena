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
            if(!item || typeof item !== "object" || Array.isArray(item)){
                errors.push(lines[i]);
                continue;
            }
            if(item.host === undefined && item.error){
                errors.push(item.code ? `[${item.code}] ${item.error}` : String(item.error));
                continue;
            }
            let host = item.host || "";
            if(item.error){
                rows.push({
                    "host": {"plaintext": host},
                    "session_id": {"plaintext": ""},
                    "username": {"plaintext": "-"},
                    "client_name": {"plaintext": "-"},
                    "active_seconds": {"plaintext": ""},
                    "idle_seconds": {"plaintext": ""},
                    "error": {"plaintext": String(item.error)},
                });
                continue;
            }
            let sessions = Array.isArray(item.sessions) ? item.sessions : [];
            if(sessions.length === 0){
                rows.push({
                    "host": {"plaintext": host},
                    "session_id": {"plaintext": ""},
                    "username": {"plaintext": "(no sessions)"},
                    "client_name": {"plaintext": "-"},
                    "active_seconds": {"plaintext": ""},
                    "idle_seconds": {"plaintext": ""},
                    "error": {"plaintext": ""},
                });
                continue;
            }
            for(let j = 0; j < sessions.length; j++){
                let s = sessions[j] || {};
                rows.push({
                    "host": {"plaintext": host},
                    "session_id": {"plaintext": String(s.session_id ?? j)},
                    "username": {"plaintext": s.username || ""},
                    "client_name": {"plaintext": s.client_name || ""},
                    "active_seconds": {"plaintext": String(s.active_seconds ?? 0)},
                    "idle_seconds": {"plaintext": String(s.idle_seconds ?? 0)},
                    "error": {"plaintext": ""},
                });
            }
        }catch(e){
            errors.push(lines[i]);
        }
    }
    if(rows.length === 0){
        return {"plaintext": errors.length > 0 ? errors.join("\n") : combined};
    }
    let tables = [{
        "headers": [
            {"plaintext": "host", "type": "string"},
            {"plaintext": "session_id", "type": "number"},
            {"plaintext": "username", "type": "string"},
            {"plaintext": "client_name", "type": "string"},
            {"plaintext": "active_seconds", "type": "number"},
            {"plaintext": "idle_seconds", "type": "number"},
            {"plaintext": "error", "type": "string", "fillWidth": true},
        ],
        "rows": rows,
        "title": "Sessions",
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
