from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import extract_credential_fields, load_json_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


class TokenMakeArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="username",
                cli_name="username",
                display_name="Username",
                description="Username to impersonate (supports user@domain.com or plain username)",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="password",
                cli_name="password",
                display_name="Password",
                description="User password",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="domain",
                cli_name="domain",
                display_name="Domain",
                description="Domain to log on to (use '.' for local accounts)",
                type=ParameterType.String,
                default_value=".",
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
                    )
                ],
            ),
            CommandParameter(
                name="netOnly",
                cli_name="netonly",
                display_name="NetOnly",
                description="Perform a LOGON32_LOGON_NEW_CREDENTIALS (netonly) logon",
                type=ParameterType.Boolean,
                default_value=True,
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
            CommandParameter(
                name="name",
                cli_name="name",
                display_name="Name",
                description="(Optional) Descriptive name for the token",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=4,
                    ),
                    ParameterGroupInfo(
                        required=False,
                        group_name="Credential Store",
                        ui_position=3,
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=TokenMakeCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        if "netonly" in dictionary_arguments and "netOnly" not in dictionary_arguments:
            dictionary_arguments = {**dictionary_arguments, "netOnly": dictionary_arguments["netonly"]}
        self.load_args_from_dictionary(dictionary_arguments)


class TokenMakeCommand(DirectSubcommandBase):
    cmd = "token-make"
    parent_command = "token"
    needs_admin = False
    script_only = False
    help_cmd = """
    Domain user:
    token-make -username <user> -password <password> -domain <domain> [-netonly true|false] [-name <label>]

    Local user:
    token-make -username <user> -password <password> -domain . [-netonly true|false]
    """
    description = "Create a new Windows logon token from credentials"
    version = 1
    author = "@checkymander"
    argument_class = TokenMakeArguments
    browser_script = BrowserScript(script_name="token", author="@checkymander")
    attackmapping = ["T1134.003"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        group_name = taskData.args.get_parameter_group_name()
        raw_domain = taskData.args.get_arg("domain")
        domain = (raw_domain or "").strip()
        net_only = bool(taskData.args.get_arg("netOnly"))
        name = (taskData.args.get_arg("name") or "").strip()

        extra_params: dict[str, object] = {}
        remove_args: tuple[str, ...] = ()

        if group_name == "Credential Store":
            username, password, realm = extract_credential_fields(taskData.args.get_arg("credential"))
            if not domain or domain == ".":
                domain = realm or "."
            extra_params = {
                "username": username,
                "password": password,
                "domain": domain,
                "netOnly": net_only,
                "name": name,
            }
            remove_args = ("credential",)
        else:
            username = (taskData.args.get_arg("username") or "").strip()
            domain_param = next((a for a in taskData.args.args if a.name == "domain"), None)
            if raw_domain is None or (not domain and not (domain_param and domain_param.user_supplied)):
                domain = "."

        identity = f"{domain}\\{username}" if domain else username
        label = f" '{name}'" if name else ""
        display = f"{identity}{label} (netOnly={net_only})"

        return self.dispatch_to_parent(
            taskData,
            "make",
            params=extra_params,
            remove_args=remove_args,
            display_params=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
