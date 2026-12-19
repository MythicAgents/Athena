function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let rows = [];
    let messages = [];
    let errors = [];
    let combined = responses.join("\n");
    let lines = combined.split(/\r?\n/);
    for(let i = 0; i < lines.length; i++){
        let line = lines[i].trim();
        if(!line){
            continue;
        }
        try{
            let data = JSON.parse(line);
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error){
                    errors.push(data.code ? `[${data.code}] ${data.error}` : String(data.error));
                    continue;
                }
                if(data.captured){
                    rows.push({
                        "status": {"plaintext": "captured"},
                        "monitors": {"plaintext": String(data.monitors ?? "")},
                        "resolution": {"plaintext": (data.width && data.height) ? `${data.width}x${data.height}` : ""},
                        "bytes": {"plaintext": String(data.bytes ?? "")},
                    });
                    continue;
                }
                if(data.interval_seconds){
                    messages.push(`Capturing screenshots every ${data.interval_seconds} seconds.`);
                    continue;
                }
            }
            messages.push(line);
        }catch(e){
            messages.push(line);
        }
    }
    if(rows.length > 0){
        let tables = [{
            "headers": [
                {"plaintext": "status", "type": "string"},
                {"plaintext": "monitors", "type": "number"},
                {"plaintext": "resolution", "type": "string"},
                {"plaintext": "bytes", "type": "number", "fillWidth": true},
            ],
            "rows": rows,
            "title": messages.length > 0 ? messages.join(" | ") : "Screenshot Capture",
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
    let all = messages.concat(errors);
    return {"plaintext": all.length > 0 ? all.join("\n") : combined};
}
