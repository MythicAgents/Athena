function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No data to display..." : "Waiting for response..."};
    }

    let latest = null;
    let fileId = "";
    for(let i = 0; i < responses.length; i++){
        let chunk = String(responses[i] || "").trim();
        if(!chunk){
            continue;
        }
        let parts = chunk.split(/\r?\n/);
        for(let j = 0; j < parts.length; j++){
            let part = parts[j].trim();
            if(!part){
                continue;
            }
            try{
                let parsed = JSON.parse(part);
                if(parsed && typeof parsed === "object" && !Array.isArray(parsed)){
                    latest = parsed;
                    if(parsed.file_id){
                        fileId = parsed.file_id;
                    }
                }
            }catch(e){
                // Ignore non-JSON chunk when looking for structured state
            }
        }
    }

    if(!latest){
        let combined = responses.join("").trim();
        return {"plaintext": combined || (task.completed ? "No data to display..." : "Waiting for response...")};
    }

    if(latest.error){
        return {"plaintext": latest.code ? `[${latest.code}] ${latest.error}` : latest.error};
    }

    let totalChunks = latest.total_chunks !== undefined ? latest.total_chunks : (latest.totalChunks || 0);
    let chunkNum = latest.chunk_num !== undefined ? latest.chunk_num : (latest.currentChunk || 0);
    let pathLabel = latest.path ? String(latest.path) : "archive";

    if(latest.status === "cancelled"){
        return {"plaintext": `Download cancelled (${chunkNum}/${totalChunks} chunks): ${pathLabel}`};
    }

    if(task.status && task.status.includes("error")){
        return {"plaintext": responses.join("").trim()};
    }

    if((task.completed || latest.status === "completed") && fileId){
        let extras = [];
        if(latest.sha256){
            extras.push(`sha256: ${latest.sha256}`);
        }
        if(latest.skipped_files){
            extras.push(`${latest.skipped_files} skipped`);
        }
        let suffix = extras.length > 0 ? ` (${extras.join(", ")})` : "";
        return {
            "download": [{
                "agent_file_id": fileId,
                "variant": "contained",
                "name": "Download",
                "plaintext": `Download the file here${suffix}: `
            }]
        };
    }

    if(task.status && task.status !== "processed" && task.status !== "processing"){
        return {"plaintext": `Downloading ${pathLabel}: ${task.status}`};
    }

    if(latest.status === "started" || chunkNum === 0){
        return {"plaintext": `Downloading ${pathLabel} (${totalChunks} total chunks)...`};
    }

    return {"plaintext": `Downloading ${pathLabel}: chunk ${chunkNum}/${totalChunks}...`};
}
