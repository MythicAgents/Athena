function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "Interactive shell session ended." : "Interactive shell session active."};
    }

    let lines = [];
    for(let i = 0; i < responses.length; i++){
        let chunk = (responses[i] || "").trim();
        if(!chunk){
            continue;
        }
        try{
            let data = JSON.parse(chunk);
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error){
                    lines.push(data.code ? `[${data.code}] ${data.error}` : data.error);
                    continue;
                }
                if(data.exited !== undefined){
                    let shellName = data.shell || "shell";
                    lines.push(`Shell '${shellName}' exited (exit code: ${data.exit_code ?? 0}).`);
                    continue;
                }
            }
            lines.push(chunk);
        }catch(e){
            lines.push(chunk);
        }
    }

    if(lines.length === 0){
        return {"plaintext": task.completed ? "Interactive shell session ended." : "Interactive shell session active."};
    }
    return {"plaintext": lines.join("\n")};
}
