from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

import re

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_port

class FarmerArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="port",
                type=ParameterType.Number,
                description="The port to run on",
                default_value = 7777,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="ssl",
                type=ParameterType.Boolean,
                description="Serve HTTPS with a self-signed certificate, or the one given by thumbprint",
                default_value=False,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="thumbprint",
                type=ParameterType.String,
                description="SHA-1 thumbprint of a certificate with a private key in the personal store. Only used with ssl",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
            CommandParameter(
                name="auth",
                type=ParameterType.ChooseOne,
                description="Authentication to ask the client for. basic catches cleartext credentials from prompted users",
                choices=["ntlm", "basic"],
                default_value="ntlm",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=3,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=False, usage=FarmerCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class FarmerCommand(CommandBase):
    cmd = "farmer"
    needs_admin = False
    description = "Farmer is a project for collecting NetNTLM hashes in a Windows domain."
    help_cmd = """
Farmer https://github.com/mdsecactivebreach/Farmer
    created by @domchell

Farmer is acts as a WebDAV server in order to catch NetNTLMv2 Authentication hashes from Windows clients.

The server will listen on the specified port and will respond to any WebDAV request with a 401 Unauthorized response. The server will then wait for the client to send the NTLMv2 authentication hash.

Running farmer again stops the server.

Usage: farmer [port] [-ssl] [-thumbprint <sha1>] [-auth ntlm|basic]
     
    """
    version = 1
    author = "@domchell, @checkymander"
    argument_class = FarmerArguments
    browser_script = BrowserScript(script_name="farmer", author="@checkymander")
    attackmapping = ["T1187"]
    attributes = CommandAttributes(
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        port = validate_port(taskData.args.get_arg("port"))
        ssl = bool(taskData.args.get_arg("ssl"))
        thumbprint = (taskData.args.get_arg("thumbprint") or "").strip()
        auth = (taskData.args.get_arg("auth") or "ntlm").strip().lower()

        if auth not in ("ntlm", "basic"):
            raise ValueError(f"Invalid auth: '{auth}'. Allowed choices: ntlm, basic.")
        if ssl and thumbprint and not re.fullmatch(r"[0-9A-Fa-f]{40}", thumbprint):
            raise ValueError("Invalid thumbprint: expected a 40 character SHA-1 thumbprint.")

        details = [f"port {port}"]
        if ssl:
            details.append(f"tls, certificate {thumbprint}" if thumbprint else "tls, self-signed certificate")
        if auth == "basic":
            details.append("basic auth")

        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        response.DisplayParams = ", ".join(details)
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
