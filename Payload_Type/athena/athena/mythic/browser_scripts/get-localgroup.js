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
        if(!data || typeof data !== "object" || Array.isArray(data)){
            return {"plaintext": combined};
        }
        let host = data.host || "(local)";
        if(Array.isArray(data.members)){
            let groupName = data.group || "";
            let rows = data.members.map(member => ({
                "host": {"plaintext": host},
                "group": {"plaintext": groupName},
                "member": {"plaintext": String(member || "")},
            }));
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "host", "type": "string"},
                        {"plaintext": "group", "type": "string"},
                        {"plaintext": "member", "type": "string", "fillWidth": true},
                    ],
                    "rows": rows,
                    "title": `Local Group Members: ${groupName}`,
                }]
            };
        }
        if(Array.isArray(data.groups)){
            let rows = data.groups.map(group => {
                if(typeof group === "string"){
                    return {
                        "host": {"plaintext": host},
                        "name": {"plaintext": group},
                        "comment": {"plaintext": ""},
                    };
                }
                return {
                    "host": {"plaintext": host},
                    "name": {"plaintext": group.name || ""},
                    "comment": {"plaintext": group.comment || ""},
                };
            });
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "host", "type": "string"},
                        {"plaintext": "name", "type": "string"},
                        {"plaintext": "comment", "type": "string", "fillWidth": true},
                    ],
                    "rows": rows,
                    "title": `Local Groups (${host})`,
                }]
            };
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
