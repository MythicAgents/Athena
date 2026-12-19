function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data)){
            if(data.error){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(Array.isArray(data.credentials)){
                let credRows = [];
                for(let i = 0; i < data.credentials.length; i++){
                    let c = data.credentials[i];
                    credRows.push({
                        "domain": {"plaintext": c.domain || ""},
                        "username": {"plaintext": c.username || ""},
                        "encrypted_hash": {"plaintext": c.encrypted_hash || ""},
                    });
                }
                let title = data.des_key
                    ? `Nidhogg Credentials (DES Key: ${data.des_key})`
                    : "Nidhogg Credentials";
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "domain", "type": "string"},
                            {"plaintext": "username", "type": "string"},
                            {"plaintext": "encrypted_hash", "type": "string", "fillWidth": true},
                        ],
                        "rows": credRows,
                        "title": title,
                    }]
                };
            }
            if(Array.isArray(data.ports)){
                let portRows = [];
                for(let i = 0; i < data.ports.length; i++){
                    let p = data.ports[i];
                    portRows.push({
                        "port": {"plaintext": String(p.port ?? "")},
                        "remote": {"plaintext": String(Boolean(p.remote))},
                        "type": {"plaintext": p.type || ""},
                    });
                }
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "port", "type": "number"},
                            {"plaintext": "remote", "type": "string"},
                            {"plaintext": "type", "type": "string", "fillWidth": true},
                        ],
                        "rows": portRows,
                        "title": data.message || `Nidhogg (${data.command || ""})`,
                    }]
                };
            }
            if(Array.isArray(data.items)){
                let itemRows = [];
                for(let i = 0; i < data.items.length; i++){
                    itemRows.push({
                        "item": {"plaintext": String(data.items[i])},
                    });
                }
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "item", "type": "string", "fillWidth": true},
                        ],
                        "rows": itemRows,
                        "title": data.message || `Nidhogg (${data.command || ""})`,
                    }]
                };
            }
            if(data.message !== undefined){
                return {"plaintext": data.command ? `[${data.command}] ${data.message}` : String(data.message)};
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
