function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(!data || typeof data !== "object" || Array.isArray(data)){
            return {"plaintext": combined};
        }
        if(data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }

        let fullPath = data.key ? `${data.hive || ""}\\${data.key}` : (data.hive || "");
        let hostSuffix = data.host ? ` on ${data.host}` : "";

        if(data.action === "query"){
            let tables = [];
            let values = Array.isArray(data.values) ? data.values : [];
            let valueRows = values.map(v => ({
                "name": {"plaintext": v.name === "" ? "(Default)" : (v.name || "")},
                "type": {"plaintext": v.type || ""},
                "value": {"plaintext": v.value !== undefined && v.value !== null ? String(v.value) : ""},
            }));
            tables.push({
                "headers": [
                    {"plaintext": "name", "type": "string"},
                    {"plaintext": "type", "type": "string"},
                    {"plaintext": "value", "type": "string", "fillWidth": true},
                ],
                "rows": valueRows,
                "title": `Values: ${fullPath}${hostSuffix}`,
            });

            let subkeys = Array.isArray(data.subkeys) ? data.subkeys : [];
            if(subkeys.length > 0){
                let subkeyRows = subkeys.map(sk => ({
                    "subkey": {"plaintext": String(sk)},
                }));
                tables.push({
                    "headers": [
                        {"plaintext": "subkey", "type": "string", "fillWidth": true},
                    ],
                    "rows": subkeyRows,
                    "title": `Subkeys: ${fullPath}${hostSuffix}`,
                });
            }
            return {"table": tables};
        }

        if(data.action === "add"){
            let valName = data.name ? data.name : "(Default)";
            let typeLabel = data.type ? ` (${data.type})` : "";
            return {"plaintext": `Added registry value '${valName}'${typeLabel} at ${fullPath}${hostSuffix} (added=${Boolean(data.added)}).`};
        }

        if(data.action === "delete"){
            let valName = data.name ? data.name : "(Default)";
            return {"plaintext": `Deleted registry value '${valName}' from ${fullPath}${hostSuffix} (deleted=${Boolean(data.deleted)}).`};
        }

        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
