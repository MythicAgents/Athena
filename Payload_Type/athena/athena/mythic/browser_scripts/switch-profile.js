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
            if(data.error && data.active_profile === undefined){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(data.active_profile !== undefined || data.previous_profile !== undefined){
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "previous_index", "type": "number"},
                            {"plaintext": "previous_profile", "type": "string"},
                            {"plaintext": "active_index", "type": "number"},
                            {"plaintext": "active_profile", "type": "string"},
                            {"plaintext": "switched", "type": "string", "fillWidth": true},
                        ],
                        "rows": [{
                            "previous_index": {"plaintext": data.previous_index !== undefined && data.previous_index !== null ? String(data.previous_index) : ""},
                            "previous_profile": {"plaintext": data.previous_profile || ""},
                            "active_index": {"plaintext": data.active_index !== undefined && data.active_index !== null ? String(data.active_index) : ""},
                            "active_profile": {"plaintext": data.active_profile || ""},
                            "switched": {"plaintext": data.switched !== undefined ? String(Boolean(data.switched)) : ""},
                        }],
                        "title": "C2 Profile Switch",
                    }]
                };
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
