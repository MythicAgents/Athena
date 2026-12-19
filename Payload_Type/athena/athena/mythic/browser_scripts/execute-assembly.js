function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("\n");
    let lines = combined.split(/\r?\n/);
    let out = [];
    for(let i = 0; i < lines.length; i++){
        let line = lines[i].trim();
        if(!line){
            continue;
        }
        try{
            let obj = JSON.parse(line);
            if(obj && typeof obj === "object" && !Array.isArray(obj)){
                if(obj.error){
                    if(out.length > 0 && !out[out.length - 1].endsWith("\n")){
                        out.push("\n");
                    }
                    out.push(obj.code ? `[${obj.code}] ${obj.error}\n` : `${obj.error}\n`);
                    continue;
                }
                if(obj.text !== undefined){
                    out.push(String(obj.text));
                    continue;
                }
            }
        }catch(e){
            // Fall back to raw line
        }
        if(out.length > 0 && !out[out.length - 1].endsWith("\n")){
            out.push("\n");
        }
        out.push(lines[i] + "\n");
    }
    let result = out.join("");
    return {"plaintext": result.length > 0 ? result : (task.completed ? "Assembly completed with no output." : "Waiting for response...")};
}
