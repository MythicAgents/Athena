function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    try{
        let single = JSON.parse(combined);
        if(Array.isArray(single)){
            if(single.length === 0){
                return {"plaintext": "No files currently hosted."};
            }
            let fileRows = [];
            for(let i = 0; i < single.length; i++){
                let file = single[i];
                fileRows.push({
                    "file_name": {"plaintext": file.file_name || ""},
                    "path": {"plaintext": file.path || ""},
                    "size": {"plaintext": file.size !== undefined && file.size !== null ? String(file.size) : "0"},
                });
            }
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "file_name", "type": "string"},
                        {"plaintext": "path", "type": "string", "fillWidth": true},
                        {"plaintext": "size", "type": "number"},
                    ],
                    "rows": fileRows,
                    "title": "Hosted HTTP Files",
                }]
            };
        }
        if(single && typeof single === "object"){
            if(single.error && single.event === undefined && single.action === undefined){
                return {"plaintext": single.code ? `[${single.code}] ${single.error}` : single.error};
            }
            if(single.action !== undefined){
                let statusText = "";
                if(single.action === "host"){
                    statusText = single.hosted ? "hosted" : "failed";
                }else if(single.action === "stop"){
                    statusText = single.stopped ? "stopped" : "failed";
                }
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "action", "type": "string"},
                            {"plaintext": "path", "type": "string", "fillWidth": true},
                            {"plaintext": "size", "type": "number"},
                            {"plaintext": "status", "type": "string"},
                        ],
                        "rows": [{
                            "action": {"plaintext": single.action || ""},
                            "path": {"plaintext": single.path || ""},
                            "size": {"plaintext": single.size !== undefined && single.size !== null ? String(single.size) : ""},
                            "status": {"plaintext": statusText},
                        }],
                        "title": "HTTP Server Action",
                    }]
                };
            }
        }
    }catch(e){
        // Fall through to NDJSON parsing for streaming start/request events
    }

    let lines = responses.join("\n").split(/\r?\n/);
    let eventRows = [];
    let errors = [];
    let rawLines = [];
    for(let i = 0; i < lines.length; i++){
        let line = lines[i].trim();
        if(!line){
            continue;
        }
        try{
            let ev = JSON.parse(line);
            if(ev && typeof ev === "object" && !Array.isArray(ev)){
                if(ev.error && ev.event === undefined){
                    errors.push(ev.code ? `[${ev.code}] ${ev.error}` : ev.error);
                    continue;
                }
                let details = [];
                if(ev.port !== undefined && ev.port !== null){
                    details.push(`port=${ev.port}`);
                }
                if(ev.body){
                    details.push(ev.body);
                }
                if(ev.error){
                    details.push(`error: ${ev.error}`);
                }
                eventRows.push({
                    "timestamp": {"plaintext": ev.timestamp || ""},
                    "event": {"plaintext": ev.event || ""},
                    "method": {"plaintext": ev.method || ""},
                    "path": {"plaintext": ev.path || ""},
                    "remote_ip": {"plaintext": ev.remote_ip || ""},
                    "status_code": {"plaintext": ev.status_code !== undefined && ev.status_code !== null ? String(ev.status_code) : ""},
                    "details": {"plaintext": details.join(" ")},
                });
            }else{
                rawLines.push(line);
            }
        }catch(e){
            rawLines.push(line);
        }
    }
    if(eventRows.length > 0){
        let tables = [{
            "headers": [
                {"plaintext": "timestamp", "type": "string"},
                {"plaintext": "event", "type": "string"},
                {"plaintext": "method", "type": "string"},
                {"plaintext": "path", "type": "string"},
                {"plaintext": "remote_ip", "type": "string"},
                {"plaintext": "status_code", "type": "number"},
                {"plaintext": "details", "type": "string", "fillWidth": true},
            ],
            "rows": eventRows,
            "title": "HTTP Server Events",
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
    let all = errors.concat(rawLines);
    if(all.length > 0){
        return {"plaintext": all.join("\n")};
    }
    return {"plaintext": combined};
}
