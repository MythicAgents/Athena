function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data)){
            if(data.error && data.status_code === undefined){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(data.status_code !== undefined || data.url !== undefined || data.method !== undefined){
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "method", "type": "string"},
                            {"plaintext": "status_code", "type": "number"},
                            {"plaintext": "url", "type": "string"},
                            {"plaintext": "body", "type": "string", "fillWidth": true},
                        ],
                        "rows": [{
                            "method": {"plaintext": data.method || ""},
                            "status_code": {"plaintext": data.status_code !== undefined && data.status_code !== null ? String(data.status_code) : ""},
                            "url": {"plaintext": data.url || ""},
                            "body": {"plaintext": data.body !== undefined && data.body !== null ? String(data.body) : ""},
                        }],
                        "title": "HTTP Response",
                    }]
                };
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
