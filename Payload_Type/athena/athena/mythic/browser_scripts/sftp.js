function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "Interactive SFTP session ended." : "Interactive SFTP session active."};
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
                if(data.action !== undefined && data.path !== undefined){
                    rows.push({
                        "action": {"plaintext": data.action || ""},
                        "path": {"plaintext": data.path || ""},
                        "file_id": {"plaintext": data.file_id || ""},
                        "chunks": {"plaintext": String(data.chunks ?? "")},
                        "completed": {"plaintext": String(Boolean(data.completed))},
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
                {"plaintext": "path", "type": "string", "fillWidth": true},
                {"plaintext": "file_id", "type": "string"},
                {"plaintext": "chunks", "type": "number"},
                {"plaintext": "completed", "type": "string"},
            ],
            "rows": rows,
            "title": "SFTP File Transfers",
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
