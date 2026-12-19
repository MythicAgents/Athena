function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }

    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": "No output from command."};
    }

    let data;
    try{
        data = JSON.parse(combined);
    }catch(e){
        return {"plaintext": combined};
    }

    if(data && typeof data === "object" && !Array.isArray(data) && data.error){
        return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
    }

    let rows = [];
    if(Array.isArray(data)){
        for(let i = 0; i < data.length; i++){
            let item = data[i];
            if(!item || typeof item !== "object"){
                continue;
            }
            rows.push({
                "ID": {"plaintext": String(item.id || "")},
                "Command": {"plaintext": String(item.command || "")},
                "Status": {"plaintext": String(item.status || "")},
            });
        }
    }else if(data && typeof data === "object"){
        for(let key in data){
            if(Object.prototype.hasOwnProperty.call(data, key)){
                rows.push({
                    "ID": {"plaintext": String(key)},
                    "Command": {"plaintext": String(data[key] || "")},
                    "Status": {"plaintext": ""},
                });
            }
        }
    }else{
        return {"plaintext": combined};
    }

    if(rows.length === 0){
        return {"plaintext": "No active jobs."};
    }

    return {
        "table": [{
            "headers": [
                {"plaintext": "ID", "type": "string", "width": 300},
                {"plaintext": "Command", "type": "string", "fillWidth": true},
                {"plaintext": "Status", "type": "string", "width": 140},
            ],
            "rows": rows,
            "title": "Jobs",
        }]
    };
}
