from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import extract_credential_fields, load_json_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


class DsConnectArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="username",
                cli_name="username",
                display_name="User Name",
                type=ParameterType.String,
                description="Username to bind with (leave blank to use current context)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="password",
                type=ParameterType.String,
                cli_name="password",
                display_name="Password",
                description="Password to bind with",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    ),
                ],
            ),
            CommandParameter(
                name="credential",
                cli_name="credential",
                display_name="Credential",
                type=ParameterType.Credential_JSON,
                description="Credential from Mythic's credential store",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Credential Store",
                        ui_position=0,
                    ),
                ],
            ),
            CommandParameter(
                name="domain",
                cli_name="domain",
                display_name="Domain",
                type=ParameterType.String,
                description="(Optional) Target domain (defaults to credential realm or current domain)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    ),
                    ParameterGroupInfo(
                        required=False,
                        group_name="Credential Store",
                        ui_position=1,
                    ),
                ],
            ),
            CommandParameter(
                name="server",
                cli_name="server",
                display_name="Server",
                type=ParameterType.String,
                description="(Optional) Domain controller hostname or IP (optionally host:port, e.g. dc01.corp.local:636 for LDAPS)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=3,
                    ),
                    ParameterGroupInfo(
                        required=False,
                        group_name="Credential Store",
                        ui_position=2,
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class DsConnectCommand(DirectSubcommandBase):
    cmd = "ds-connect"
    parent_command = "ds"
    needs_admin = False
    script_only = False
    help_cmd = """
    Bind using current context:
    ds-connect [-domain <domain>] [-server <server>]

    Bind using explicit credentials:
    ds-connect -username <user> -password <password> [-domain <domain>] [-server <server>]
    """
    description = "Bind to an LDAP Domain Controller"
    version = 1
    author = "@checkymander"
    argument_class = DsConnectArguments
    browser_script = BrowserScript(script_name="ds", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        group_name = taskData.args.get_parameter_group_name()
        domain = (taskData.args.get_arg("domain") or "").strip()
        server = (taskData.args.get_arg("server") or "").strip()

        extra_params: dict[str, object] = {}
        remove_args: tuple[str, ...] = ()

        if group_name == "Credential Store":
            username, password, realm = extract_credential_fields(taskData.args.get_arg("credential"))
            if not domain:
                domain = realm
            extra_params = {
                "username": username,
                "password": password,
                "domain": domain,
                "server": server,
            }
            remove_args = ("credential",)
        else:
            username = (taskData.args.get_arg("username") or "").strip()
            password = taskData.args.get_arg("password") or ""
            if bool(username) != bool(password):
                raise ValueError("Both username and password must be specified when providing credentials.")

        target = server or domain or "current domain"
        if username:
            has_explicit_domain = "\\" in username or "@" in username
            identity = f"{domain}\\{username}" if domain and not has_explicit_domain else username
            display = f"{target} as {identity}"
        else:
            display = f"{target} (current context)"

        return self.dispatch_to_parent(
            taskData,
            "connect",
            params=extra_params,
            remove_args=remove_args,
            display_params=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
