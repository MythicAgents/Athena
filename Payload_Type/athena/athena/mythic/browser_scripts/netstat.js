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
        if(!Array.isArray(data)){
            return {"plaintext": combined};
        }
        let rows = [];
        for(let i = 0; i < data.length; i++){
            let conn = data[i];
            rows.push({
                "protocol": {"plaintext": conn.protocol || ""},
                "local_address": {"plaintext": conn.local_address || ""},
                "local_port": {"plaintext": String(conn.local_port ?? "")},
                "remote_address": {"plaintext": conn.remote_address || ""},
                "remote_port": {"plaintext": String(conn.remote_port ?? "")},
                "state": {"plaintext": conn.state || ""},
                "pid": {"plaintext": String(conn.pid ?? "")},
            });
        }
        return {
            "table": [{
                "headers": [
                    {"plaintext": "protocol", "type": "string"},
                    {"plaintext": "local_address", "type": "string"},
                    {"plaintext": "local_port", "type": "number"},
                    {"plaintext": "remote_address", "type": "string"},
                    {"plaintext": "remote_port", "type": "number"},
                    {"plaintext": "state", "type": "string"},
                    {"plaintext": "pid", "type": "number"},
                ],
                "rows": rows,
                "title": "Network Connections",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
