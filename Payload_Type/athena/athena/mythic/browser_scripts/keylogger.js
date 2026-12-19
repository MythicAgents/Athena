function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let lines = responses.join("\n").split(/\r?\n/);
    let rows = [];
    let errors = [];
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
                if(data.action !== undefined || data.running !== undefined){
                    rows.push({
                        "action": {"plaintext": data.action || ""},
                        "running": {"plaintext": String(Boolean(data.running))},
                        "message": {"plaintext": data.message || ""},
                    });
                    continue;
                }
            }
            errors.push(line);
        }catch(e){
            errors.push(line);
        }
    }
    if(rows.length > 0){
        let tables = [{
            "headers": [
                {"plaintext": "action", "type": "string"},
                {"plaintext": "running", "type": "string"},
                {"plaintext": "message", "type": "string", "fillWidth": true},
            ],
            "rows": rows,
            "title": "Keylogger Status",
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
    return {"plaintext": errors.length > 0 ? errors.join("\n") : responses.join("\n")};
}
