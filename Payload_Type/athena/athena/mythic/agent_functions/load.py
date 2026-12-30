from .athena_utils import plugin_utilities, message_utilities, mythicrpc_utilities, plugin_build
from .athena_utils.param_utilities import load_json_arguments
from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
import asyncio
import json
import base64
import os
import shutil
import subprocess
import threading

PYTHON_COMMANDS = frozenset({"python-exec", "python-load"})
PYTHON_RUNTIME_LIBS = (
    "System.CodeDom.dll",
    "Microsoft.Scripting.Metadata.dll",
    "Microsoft.Scripting.dll",
    "Microsoft.Dynamic.dll",
    "IronPython.dll",
    "IronPython.Modules.dll",
)

class LoadArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="command", cli_name="command", display_name="Command to Load", type=ParameterType.ChooseOne,
                choices_are_all_commands=True,
                description="Load Command",
                parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="Default"
                ),
                ParameterGroupInfo(
                    required=True,
                    group_name="Custom"
                )
                ]
            ),
            CommandParameter(
                name="commandFile",
                type=ParameterType.File,
                description="Custom plugin DLL to load",
                parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="Custom"
                )]
            )
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=LoadCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)



class LoadCommand(CommandBase):
    cmd = "load"
    needs_admin = False
    help_cmd = "load cmd"
    description = "This loads a new plugin into memory via the C2 channel."
    version = 1
    author = "@checkymander"
    parameters = []
    attackmapping = ["T1129", "T1059.002", "T1620"]
    argument_class = LoadArguments
    browser_script = BrowserScript(script_name="load", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=True
    )

    async def create_go_tasking(self, taskData: MythicCommandBase.PTTaskMessageAllData) -> MythicCommandBase.PTTaskCreateTaskingMessageResponse:
        response = MythicCommandBase.PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
        )
        groupName = taskData.args.get_parameter_group_name()
        if groupName == "Custom":
            file = await SendMythicRPCFileGetContent(MythicRPCFileGetContentMessage(taskData.args.get_arg("commandFile")))
            
            if file.Success:
                file_contents = base64.b64encode(file.Content)
                taskData.args.add_arg("asm", file_contents.decode("utf-8"), parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="Custom"
                )])
            else:
                await message_utilities.send_agent_message("Failed to get file contents: " + file.Error, taskData.Task)
                raise Exception("Failed to get file contents: " + file.Error)
            
            return response

        command = taskData.args.get_arg('command')

        command_plugins = plugin_utilities.get_plugin_subcommands()

        # Check if command is loadable via another parent plugin
        for parent_plugin, subcommands in command_plugins.items():
            if command in subcommands:
                msg = f"Please load {parent_plugin} to enable this command"
                await message_utilities.send_agent_message(msg, taskData.Task)
                raise Exception(msg)

        if command in plugin_utilities.get_builtin_commands():
            msg = f"'{command}' is a built-in command and does not need to be loaded."
            await message_utilities.send_agent_message(msg, taskData.Task)
            raise Exception(msg)

        command_libraries = {
            "ds": [{"libraryname": "System.DirectoryServices.Protocols.dll"}],
            "ssh": [{"libraryname": "Renci.SshNet.dll"}, {"libraryname": "BouncyCastle.Cryptography.dll"}],
            "sftp": [{"libraryname": "Renci.SshNet.dll"}, {"libraryname": "BouncyCastle.Cryptography.dll"}],
            "smb": [
                {"libraryname": "H.Formatters.dll"},
                {"libraryname": "H.Formatters.System.Text.Json.dll"},
                {"libraryname": "NamedPipeServerStream.NetFrameworkVersion.dll"},
                {"libraryname": "H.Pipes.dll"},
                {"libraryname": "H.Pipes.AccessControl.dll"},
            ],
            "screenshot": [
                {"libraryname": "Microsoft.Win32.SystemEvents.dll"},
                {"libraryname": "System.Private.Windows.Core.dll"},
                {"libraryname": "System.Private.Windows.GdiPlus.dll"},
                {"libraryname": "System.Drawing.Common.dll"},
            ],
            # Add more commands as needed
        }

        plugin_dir_path_platform_specific = os.path.join(self.agent_code_path,f"{command.lower()}-{taskData.Payload.OS.lower()}")
        plugin_dir_path_generic = os.path.join(self.agent_code_path,command)
        plugin_dir_path = ""

        if not os.path.isdir(plugin_dir_path_platform_specific):
            if not os.path.isdir(plugin_dir_path_generic):
                raise Exception(f"Failed to compile plugin (Folder: {plugin_dir_path_generic} doesn't exist)")
            else:
                valid_path = plugin_dir_path_generic
        else:
            valid_path = plugin_dir_path_platform_specific

        plugin_dll_platform_specific = os.path.join(valid_path,"bin", "Release","net10.0",f"{command.lower()}-{taskData.Payload.OS.lower()}.dll")
        plugin_dll_generic = os.path.join(valid_path,"bin", "Release","net10.0",f"{command.lower()}.dll")

        payload_obfuscated = any(
            str(param.Name).lower() == "obfuscate" and str(param.Value).lower() == "true"
            for param in (taskData.BuildParameters or [])
        )
        if payload_obfuscated:
            # An obfuscated payload only loads plugins obfuscated with its own UUID.
            dllBytes, _ = await asyncio.to_thread(
                plugin_build.build_plugin, self.agent_code_path, os.path.basename(valid_path), taskData.Payload.UUID
            )
        else:
            await self.compile_command(valid_path, taskData.Payload.UUID)

            # Try OS dependant first
            if not os.path.isfile(plugin_dll_platform_specific):
                if not os.path.isfile(plugin_dll_generic):
                    raise Exception("Failed to compile plugin, plugin not located at: " + plugin_dll_generic)
                else:
                    valid_path = plugin_dll_generic
            else:
                valid_path = plugin_dll_platform_specific

            with open(valid_path, 'rb') as file:
                dllBytes = file.read()

        encodedBytes = base64.b64encode(dllBytes)

        # Check if command requires 3rd party libraries
        if command in command_libraries:
            for lib in command_libraries[command]:
                print("Kicking off load-assembly for " + json.dumps(lib))
                createSubtaskMessage = MythicRPCTaskCreateSubtaskMessage(taskData.Task.ID,
                                                                        CommandName="load-assembly",
                                                                        Params=json.dumps(lib),
                                                                        ParameterGroupName="InternalLib"
                                                                        )
                subtask = await SendMythicRPCTaskCreateSubtask(createSubtaskMessage)
                if subtask is not None and hasattr(subtask, "Success") and not subtask.Success:
                    raise Exception(
                        f"Failed to queue load-assembly subtask for {lib['libraryname']}: {getattr(subtask, 'Error', '')}"
                    )

        if command in PYTHON_COMMANDS:
            await self._load_python_runtime(taskData, payload_obfuscated)

        if command in command_plugins:
            resp = await SendMythicRPCCallbackAddCommand(MythicRPCCallbackAddCommandMessage(
                TaskID = taskData.Task.ID,
                Commands = command_plugins[command]
            ))
            if not resp.Success:
                raise Exception("Failed to add commands to callback: " + resp.Error)



        taskData.args.add_arg("asm", encodedBytes.decode(), parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="Default"
                )])
        
        return response
    
    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass

    async def get_commands(self, response: AgentResponse):
        pass

    async def _load_python_runtime(self, taskData: PTTaskMessageAllData, payload_obfuscated: bool) -> None:
        """Stage IronPython runtime DLLs and dispatch load-assembly subtasks for Agent.Managers.Python."""
        py_mgr_dir = os.path.join(self.agent_code_path, "Agent.Managers.Python")
        py_mgr_bin = os.path.join(py_mgr_dir, "bin", "Release", "net10.0")
        common_bin = os.path.join(self.agent_code_path, "bin", "common")
        os.makedirs(common_bin, exist_ok=True)

        missing_libs = [
            lib for lib in PYTHON_RUNTIME_LIBS
            if not os.path.isfile(os.path.join(common_bin, lib))
        ]
        if missing_libs or not payload_obfuscated:
            await self.compile_command(py_mgr_dir, taskData.Payload.UUID)
            for lib in missing_libs:
                src = os.path.join(py_mgr_bin, lib)
                if not os.path.isfile(src):
                    raise FileNotFoundError(f"Expected IronPython runtime library not found at: {src}")
                dst = os.path.join(common_bin, lib)
                tmp_dst = os.path.join(common_bin, f".{lib}.{os.getpid()}.{threading.get_ident()}.tmp")
                shutil.copy2(src, tmp_dst)
                os.replace(tmp_dst, dst)

        if payload_obfuscated:
            py_mgr_bytes, py_mgr_name = await asyncio.to_thread(
                plugin_build.build_plugin, self.agent_code_path, "Agent.Managers.Python", taskData.Payload.UUID
            )
        else:
            py_mgr_dll = os.path.join(py_mgr_bin, "Agent.Managers.Python.dll")
            if not os.path.isfile(py_mgr_dll):
                raise FileNotFoundError(f"Failed to compile Agent.Managers.Python: {py_mgr_dll}")
            with open(py_mgr_dll, "rb") as f:
                py_mgr_bytes = f.read()
            py_mgr_name = "Agent.Managers.Python.dll"

        for lib in PYTHON_RUNTIME_LIBS:
            subtask_msg = MythicRPCTaskCreateSubtaskMessage(
                taskData.Task.ID,
                CommandName="load-assembly",
                Params=json.dumps({"libraryname": lib}),
                ParameterGroupName="InternalLib",
            )
            subtask = await SendMythicRPCTaskCreateSubtask(subtask_msg)
            if not subtask.Success:
                raise Exception(f"Failed to queue load-assembly subtask for {lib}: {subtask.Error}")

        file_resp = await mythicrpc_utilities.create_mythic_file(
            taskData.Task.ID, py_mgr_bytes, py_mgr_name, delete_after_fetch=True
        )
        mgr_subtask_msg = MythicRPCTaskCreateSubtaskMessage(
            taskData.Task.ID,
            CommandName="load-assembly",
            Params=json.dumps({"library": file_resp.AgentFileId}),
            ParameterGroupName="Default",
        )
        mgr_subtask = await SendMythicRPCTaskCreateSubtask(mgr_subtask_msg)
        if not mgr_subtask.Success:
            raise Exception(f"Failed to queue load-assembly subtask for {py_mgr_name}: {mgr_subtask.Error}")

    async def compile_command(self, plugin_folder_path, uuid):
        p = subprocess.Popen(["dotnet", "build", "-c", "Release", "/p:PayloadUUID={}".format(uuid)], cwd=plugin_folder_path)
        p.wait()
        streamdata = p.communicate()[0]
        rc = p.returncode
        if rc != 0:
            raise Exception("Error compiling: " + str(streamdata))

