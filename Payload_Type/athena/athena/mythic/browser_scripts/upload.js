function(task, responses){
    function formatBytes(bytes){
        if(bytes === null || bytes === undefined || isNaN(bytes) || bytes < 0){
            return "";
        }
        if(bytes === 0){
            return "0 B";
        }
        const units = ["B", "KB", "MB", "GB", "TB", "PB"];
        let idx = 0;
        let value = Number(bytes);
        while(value >= 1024 && idx < units.length - 1){
            value /= 1024;
            idx++;
        }
        return idx === 0 ? `${value} ${units[idx]}` : `${value.toFixed(2)} ${units[idx]}`;
    }

    if(responses.length === 0){
        if(!task.completed){
            return {"plaintext": task.status ? task.status : "Uploading file..."};
        }
        return {"plaintext": "No output from command."};
    }

    let latest = null;
    for(let i = responses.length - 1; i >= 0; i--){
        let chunk = String(responses[i] || "").trim();
        if(!chunk){
            continue;
        }
        try{
            let parsed = JSON.parse(chunk);
            if(parsed && typeof parsed === "object" && !Array.isArray(parsed)){
                latest = parsed;
                break;
            }
        }catch(e){
            // Fall through
        }
    }

    if(!latest){
        let combined = responses.join("").trim();
        if(!combined && !task.completed){
            return {"plaintext": task.status ? task.status : "Uploading file..."};
        }
        return {"plaintext": combined || "No output from command."};
    }

    if(latest.error){
        return {"plaintext": latest.code ? `[${latest.code}] ${latest.error}` : latest.error};
    }

    if(latest.path !== undefined){
        let hostSuffix = latest.host ? ` on ${latest.host}` : "";
        let sizeSuffix = latest.bytes_written !== undefined ? ` (${formatBytes(latest.bytes_written)})` : "";
        let hashSuffix = latest.sha256 ? ` [sha256: ${latest.sha256}]` : "";
        return {"plaintext": `Uploaded ${latest.path}${hostSuffix}${sizeSuffix}${hashSuffix}`};
    }

    return {"plaintext": responses.join("").trim()};
}
