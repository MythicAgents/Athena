from .athena_utils import plugin_utilities, message_utilities, plugin_build
from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
import asyncio
import json
import base64
import os
import subprocess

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
                description="List of hosts in a newline separated file",
                parameter_group_info=[ParameterGroupInfo(
                    required=True,
                    group_name="Custom"
                )]
            )
        ]

    async def parse_arguments(self):
        if self.command_line[0] == "{":
                tmpjson = json.loads(self.command_line)
                self.load_args_from_json_string(json.dumps(tmpjson))
        else:
                self.load_args_from_json_string(self.command_line)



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

        command_libraries = {
            "ldap": [{"libraryname": "System.DirectoryServices.Protocols.dll", "target": "plugin"}],
            "ssh": [{"libraryname": "Renci.SshNet.dll", "target": "plugin"},{"libraryname":"BouncyCastle.Cryptography.dll", "target":"plugin"}],
            "sftp": [{"libraryname": "Renci.SshNet.dll", "target": "plugin"},{"libraryname":"BouncyCastle.Cryptography.dll", "target":"plugin"}],
            "p2p-smb": [
                {"libraryname": "H.Formatters.dll", "target": "plugin"},
                {"libraryname": "H.Formatters.System.Text.Json.dll", "target": "plugin"},
                {"libraryname": "NamedPipeServerStream.NetFrameworkVersion.dll", "target": "plugin"},
                {"libraryname": "H.Pipes.dll", "target": "plugin"},
                {"libraryname": "H.Pipes.AccessControl.dll", "target": "plugin"},
            ],
            "screenshot": [
                {"libraryname": "Microsoft.Win32.SystemEvents.dll", "target": "plugin"},
                {"libraryname": "System.Private.Windows.Core.dll", "target": "plugin"},
                {"libraryname": "System.Private.Windows.GdiPlus.dll", "target": "plugin"},
                {"libraryname": "System.Drawing.Common.dll", "target": "plugin"},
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

    async def compile_command(self, plugin_folder_path, uuid):
        p = subprocess.Popen(["dotnet", "build", "-c", "Release", "/p:PayloadUUID={}".format(uuid)], cwd=plugin_folder_path)
        p.wait()
        streamdata = p.communicate()[0]
        rc = p.returncode
        if rc != 0:
            raise Exception("Error compiling: " + str(streamdata))

