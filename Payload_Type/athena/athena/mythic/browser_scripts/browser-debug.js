function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "Interactive browser-debug session ended." : "Interactive browser-debug session active."};
    }
    let lines = responses.join("\n").split(/\r?\n/);
    let rows = [];
    let messages = [];
    for(let i = 0; i < lines.length; i++){
        let line = lines[i].trim();
        if(!line){
            continue;
        }
        try{
            let data = JSON.parse(line);
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error){
                    messages.push(data.code ? `[${data.code}] ${data.error}` : String(data.error));
                    continue;
                }
                if(data.filename !== undefined && data.downloaded !== undefined){
                    rows.push({
                        "filename": {"plaintext": data.filename || ""},
                        "bytes": {"plaintext": String(data.bytes ?? "")},
                        "downloaded": {"plaintext": String(Boolean(data.downloaded))},
                    });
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
                {"plaintext": "filename", "type": "string", "fillWidth": true},
                {"plaintext": "bytes", "type": "number"},
                {"plaintext": "downloaded", "type": "string"},
            ],
            "rows": rows,
            "title": "Browser Debug Downloads",
        }];
        if(messages.length > 0){
            tables.push({
                "headers": [
                    {"plaintext": "message", "type": "string", "fillWidth": true},
                ],
                "rows": messages.map(function(msg){
                    return {"message": {"plaintext": String(msg)}};
                }),
                "title": "Messages",
            });
        }
        return {"table": tables};
    }
    return {"plaintext": messages.length > 0 ? messages.join("\n") : responses.join("\n")};
}
