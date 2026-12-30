function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data) && data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }

        if(Array.isArray(data)){
            let rows = data.map(t => ({
                "token_id": {"plaintext": String(t.token_id ?? "")},
                "name": {"plaintext": t.name || ""},
                "user": {"plaintext": t.user || ""},
            }));
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "token_id", "type": "number"},
                        {"plaintext": "name", "type": "string"},
                        {"plaintext": "user", "type": "string", "fillWidth": true},
                    ],
                    "rows": rows,
                    "title": "Tracked Tokens",
                }]
            };
        }

        if(data && typeof data === "object" && data.action){
            let rows = [{
                "action": {"plaintext": data.action || ""},
                "token_id": {"plaintext": String(data.token_id ?? "")},
                "user": {"plaintext": data.user || ""},
                "description": {"plaintext": data.description || ""},
                "process_id": {"plaintext": String(data.process_id ?? 0)},
                "handle": {"plaintext": String(data.handle ?? 0)},
            }];
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "action", "type": "string"},
                        {"plaintext": "token_id", "type": "number"},
                        {"plaintext": "user", "type": "string"},
                        {"plaintext": "description", "type": "string", "fillWidth": true},
                        {"plaintext": "process_id", "type": "number"},
                        {"plaintext": "handle", "type": "number"},
                    ],
                    "rows": rows,
                    "title": data.action === "steal" ? "Stolen Token" : (data.action === "remove" ? "Removed Token" : "Created Token"),
                }]
            };
        }

        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
