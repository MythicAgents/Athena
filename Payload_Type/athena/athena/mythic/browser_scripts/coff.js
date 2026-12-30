function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("\n").trim();
    if(!combined){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data) && data.event === undefined){
            if(data.error){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(data.output !== undefined){
                let text = String(data.output);
                if(data.exit_code !== undefined){
                    text = text.length > 0
                        ? `${text.replace(/\r?\n$/, "")}\nExit Code: ${data.exit_code}`
                        : `Exit Code: ${data.exit_code}`;
                }
                return {"plaintext": text};
            }
            return {"plaintext": combined};
        }
    }catch(e){
        // Fall through to NDJSON rendering for streamed async COFF events.
    }

    let output = "";
    let errors = [];
    let startedFn = null;
    let exitCode = null;
    let cancelled = false;
    let rawLines = combined.split(/\r?\n/);

    for(let i = 0; i < rawLines.length; i++){
        let rawLine = rawLines[i].trim();
        if(!rawLine){
            continue;
        }
        try{
            let record = JSON.parse(rawLine);
            if(!record || typeof record !== "object" || Array.isArray(record)){
                output += rawLine;
                continue;
            }
            if(record.error){
                errors.push(record.code ? `[${record.code}] ${record.error}` : record.error);
            }else if(record.event === "started"){
                startedFn = record.function || "go";
            }else if(record.event === "output" && record.output !== undefined){
                output += String(record.output);
            }else if(record.event === "completed"){
                if(record.exit_code !== undefined){
                    exitCode = record.exit_code;
                }
                cancelled = record.cancelled === true;
            }else if(record.output !== undefined){
                output += String(record.output);
            }
        }catch(e){
            output += rawLine;
        }
    }

    if(errors.length > 0 && output.length === 0){
        return {"plaintext": errors.join("\n")};
    }
    if(output.length === 0 && errors.length === 0 && startedFn !== null && exitCode === null && !task.completed){
        return {"plaintext": `[*] Async COFF running (${startedFn})...`};
    }

    let result = output;
    if(errors.length > 0){
        result = result.length > 0
            ? `${result.replace(/\r?\n$/, "")}\n${errors.join("\n")}`
            : errors.join("\n");
    }
    if(exitCode !== null){
        let suffix = cancelled ? " (cancelled)" : "";
        result = result.length > 0
            ? `${result.replace(/\r?\n$/, "")}\nExit Code: ${exitCode}${suffix}`
            : `Exit Code: ${exitCode}${suffix}`;
    }
    return {"plaintext": result};
}
