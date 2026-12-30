from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_port


class TcpArguments(TaskArguments):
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
                description="The host or IP to connect to (or host/link ID to unlink).",
                default_value="",
                parameter_group_info=[ParameterGroupInfo(ui_position=1, required=False)],
            ),
            CommandParameter(
                name="port",
                cli_name="port",
                display_name="Port",
                type=ParameterType.Number,
                description="TCP port the target agent is listening on.",
                default_value=0,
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
        load_json_arguments(self, require_args=False)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class TcpCommand(CommandBase):
    cmd = "tcp"
    needs_admin = False
    help_cmd = """Prefer the dedicated commands: tcp-link, tcp-unlink, tcp-list

tcp link <hostname> <port>
tcp unlink [hostname|link_id] [port]
tcp list
    """
    description = "Initiate a connection with a TCP P2P Athena agent."
    version = 1
    is_exit = False
    is_file_browse = False
    is_process_list = False
    is_download_file = False
    is_remove_file = False
    is_upload_file = False
    author = "@checkymander"
    argument_class = TcpArguments
    browser_script = BrowserScript(script_name="tcp", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
        supported_os=[SupportedOS.Windows, SupportedOS.Linux, SupportedOS.MacOS],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )

        action = (taskData.args.get_arg("action") or "").strip().lower()
        hostname = (taskData.args.get_arg("hostname") or "").strip()
        raw_port = taskData.args.get_arg("port")
        link_id = (taskData.args.get_arg("link_id") or "").strip()

        port = 0
        if raw_port is not None and str(raw_port).strip() != "":
            try:
                port = int(str(raw_port).strip())
            except (TypeError, ValueError):
                response.Success = False
                response.Error = "Invalid port: expected an integer between 1 and 65535."
                return response

        if action == "link":
            if not hostname:
                response.Success = False
                response.Error = "Both hostname and a valid port (1-65535) are required for 'link'."
                return response
            try:
                port = validate_port(port, "port")
            except ValueError as exc:
                response.Success = False
                response.Error = str(exc)
                return response
            taskData.args.set_arg("port", port)
            response.DisplayParams = f"link to {hostname}:{port}"
        elif action == "unlink":
            # Reject negative ports (e.g. -1) that the agent treats as <= 0
            # ("unspecified") and unlinks the active peer.
            if port != 0:
                try:
                    port = validate_port(port, "port")
                except ValueError as exc:
                    response.Success = False
                    response.Error = str(exc)
                    return response
                taskData.args.set_arg("port", port)

            if link_id:
                response.DisplayParams = f"unlink {link_id}"
            elif hostname and port > 0:
                response.DisplayParams = f"unlink from {hostname}:{port}"
            elif hostname:
                response.DisplayParams = f"unlink from {hostname}"
            elif port > 0:
                response.DisplayParams = f"unlink port {port}"
            else:
                response.DisplayParams = "unlink"
        elif action == "list":
            response.DisplayParams = "list"
        else:
            response.Success = False
            response.Error = f"Unknown action '{action}'. Expected link, unlink, or list."
            return response

        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
