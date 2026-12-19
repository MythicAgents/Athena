import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import extract_credential_fields, parse_cli_arguments


class SftpArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="hostname",
                cli_name="hostname",
                display_name="Host Name",
                description="Target IP or hostname (optionally host:port, default 22)",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    ),
                    ParameterGroupInfo(
                        required=True,
                        group_name="SSH Key",
                        ui_position=0,
                    ),
                    ParameterGroupInfo(
                        required=True,
                        group_name="Credential Store",
                        ui_position=0,
                    ),
                ],
            ),
            CommandParameter(
                name="username",
                cli_name="username",
                display_name="Username",
                description="Username to authenticate with",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=1,
                    ),
                    ParameterGroupInfo(
                        required=True,
                        group_name="SSH Key",
                        ui_position=1,
                    ),
                ],
            ),
            CommandParameter(
                name="password",
                cli_name="password",
                display_name="Password / Passphrase",
                description="User password (or optional private key passphrase)",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=2,
                    ),
                    ParameterGroupInfo(
                        required=False,
                        group_name="SSH Key",
                        ui_position=3,
                    ),
                ],
            ),
            CommandParameter(
                name="keypath",
                cli_name="keypath",
                display_name="Key Path",
                description="Path on the agent host to an SSH private key file",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="SSH Key",
                        ui_position=2,
                    ),
                ],
            ),
            CommandParameter(
                name="credential",
                cli_name="credential",
                display_name="Credential",
                description="Credential from Mythic's credential store",
                type=ParameterType.Credential_JSON,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Credential Store",
                        ui_position=1,
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("hostname", "username", "password", "keypath"),
            require_args=True,
            usage=SftpCommand.help_cmd,
        )
        if self.get_arg("keypath"):
            self.parameter_group_name = "SSH Key"

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class SftpCommand(CommandBase):
    cmd = "sftp"
    needs_admin = False
    help_cmd = """
    Open an interactive SFTP session:
    sftp -hostname <host[:port]> -username <user> -password <password>
    sftp -hostname <host[:port]> -username <user> -keypath </path/to/key> [-password <passphrase>]

    Interactive session commands:
      get <remote_path>               - Download a remote file via Mythic
      put <file_id> <remote_path>     - Upload a Mythic file to remote path
      ls [path]                       - List directory contents
      cd <path>                       - Change working directory
      pwd                             - Print current working directory
      mkdir <path>                    - Create a directory
      delete <path> / rmdir <path>    - Delete a file or directory
      cat <remote_path>               - Print contents of a remote file
      exit / bye                      - Disconnect the SFTP session
      help                            - Show available commands
    """
    description = "Open an interactive SFTP session to a remote host"
    version = 1
    supported_ui_features = ["task_response:interactive"]
    author = "@checkymander"
    argument_class = SftpArguments
    attackmapping = ["T1071.002"]
    browser_script = BrowserScript(script_name="sftp", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        group_name = taskData.args.get_parameter_group_name()
        hostname = (taskData.args.get_arg("hostname") or "").strip()

        if group_name == "Credential Store":
            username, password, _ = extract_credential_fields(taskData.args.get_arg("credential"))
            keypath = ""
        else:
            username = (taskData.args.get_arg("username") or "").strip()
            password = str(taskData.args.get_arg("password") or "")
            keypath = (taskData.args.get_arg("keypath") or "").strip()

        payload = {
            "hostname": hostname,
            "username": username,
            "password": password,
            "keypath": keypath,
        }
        taskData.args.set_manual_args(json.dumps(payload))

        auth_desc = f"key {keypath}" if keypath else "password"
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"{username}@{hostname} ({auth_desc})",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
