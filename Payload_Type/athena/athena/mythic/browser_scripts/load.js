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
                if(data.error && data.command === undefined){
                    errors.push(data.code ? `[${data.code}] ${data.error}` : String(data.error));
                }else{
                    rows.push({
                        "command": {"plaintext": data.command || ""},
                        "loaded": {"plaintext": String(Boolean(data.loaded))},
                        "error": {"plaintext": data.error ? String(data.error) : ""},
                    });
                }
            }else{
                errors.push(line);
            }
        }catch(e){
            errors.push(line);
        }
    }
    if(rows.length === 0 && errors.length > 0){
        return {"plaintext": errors.join("\n")};
    }
    if(rows.length > 0){
        let tables = [{
            "headers": [
                {"plaintext": "command", "type": "string"},
                {"plaintext": "loaded", "type": "string"},
                {"plaintext": "error", "type": "string", "fillWidth": true},
            ],
            "rows": rows,
            "title": "Plugin Load Result",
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
    return {"plaintext": responses.join("\n")};
}
