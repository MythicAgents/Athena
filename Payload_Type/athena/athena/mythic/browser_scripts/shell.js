function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "Interactive shell session ended." : "Interactive shell session active."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data)){
            if(data.error){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(data.exited !== undefined){
                let shellName = data.shell || "shell";
                return {"plaintext": `Shell '${shellName}' exited (exit code: ${data.exit_code ?? 0}).`};
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
