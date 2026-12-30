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
        if(data && typeof data === "object" && !Array.isArray(data) && data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        if(Array.isArray(data)){
            if(data.length === 0){
                return {"plaintext": "No C2 profiles configured."};
            }
            let rows = data.map(p => ({
                "index": {"plaintext": p.index !== undefined && p.index !== null ? String(p.index) : ""},
                "name": {"plaintext": p.name || "", "fillWidth": true},
                "active": {"plaintext": String(Boolean(p.active))},
            }));
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "index", "type": "number"},
                        {"plaintext": "name", "type": "string", "fillWidth": true},
                        {"plaintext": "active", "type": "string"},
                    ],
                    "rows": rows,
                    "title": "Configured C2 Profiles",
                }]
            };
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
