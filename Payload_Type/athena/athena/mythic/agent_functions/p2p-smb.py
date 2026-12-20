from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

class P2pSmbArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                type=ParameterType.ChooseOne,
                choices=[
                    "link",
                    "unlink",
                    "list",
                ],
                description="Action to perform",
                default_value="list",
                parameter_group_info=[ParameterGroupInfo(ui_position=0, required=True)],
            ),
            CommandParameter(
                name="hostname",
                cli_name="hostname",
                display_name="Hostname",
                type=ParameterType.String,
                description="The host to connect to (or host/link ID to unlink).",
                default_value="",
                parameter_group_info=[ParameterGroupInfo(ui_position=1, required=False)],
            ),
            CommandParameter(
                name="pipename",
                cli_name="pipename",
                display_name="Pipe Name",
                type=ParameterType.String,
                description="The name of the pipe the agent is listening on.",
                default_value="",
                parameter_group_info=[ParameterGroupInfo(ui_position=2, required=False)],
            ),
            CommandParameter(
                name="link_id",
                cli_name="link_id",
                display_name="Link ID",
                type=ParameterType.String,
                description="Optional link ID or linked agent UUID to unlink.",
                default_value="",
                parameter_group_info=[ParameterGroupInfo(ui_position=3, required=False)],
            ),
        ]

    async def parse_arguments(self):
        if len(self.command_line) == 0:
            return
        if self.command_line[0] == "{":
            self.load_args_from_json_string(self.command_line)
            return

        parts = self.command_line.strip().split()
        if not parts:
            return

        self.add_arg("action", parts[0].lower())
        if len(parts) >= 2:
            self.add_arg("hostname", parts[1])
        if len(parts) >= 3:
            self.add_arg("pipename", parts[2])


class P2pSmbCommand(CommandBase):
    cmd = "p2p-smb"
    needs_admin = False
    help_cmd = """Prefer the dedicated commands: smb-link, smb-unlink, smb-list

p2p-smb link <hostname> <pipename>
p2p-smb unlink [hostname|link_id] [pipename]
p2p-smb list
    """
    description = "Initiate a connection with a SMB Athena agent."
    version = 1
    is_exit = False
    is_file_browse = False
    is_process_list = False
    is_download_file = False
    is_remove_file = False
    is_upload_file = False
    author = "@checkymander"
    argument_class = P2pSmbArguments
    browser_script = BrowserScript(script_name="p2p-smb", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
        supported_os=[SupportedOS.Windows]
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )

        action = (taskData.args.get_arg("action") or "").strip().lower()
        hostname = (taskData.args.get_arg("hostname") or "").strip()
        pipename = (taskData.args.get_arg("pipename") or "").strip()
        link_id = (taskData.args.get_arg("link_id") or "").strip()

        if action == "link":
            if not hostname or not pipename:
                response.Success = False
                response.Error = "Both hostname and pipename are required for 'link'."
                return response
            response.DisplayParams = f"link to {hostname} with pipe {pipename}"
        elif action == "unlink":
            if link_id:
                response.DisplayParams = f"unlink {link_id}"
            elif hostname and pipename:
                response.DisplayParams = f"unlink from {hostname} with pipe {pipename}"
            elif hostname:
                response.DisplayParams = f"unlink from {hostname}"
            elif pipename:
                response.DisplayParams = f"unlink pipe {pipename}"
            else:
                response.DisplayParams = "unlink"
        elif action == "list":
            response.DisplayParams = "list"

        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass