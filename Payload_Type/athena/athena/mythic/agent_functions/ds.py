from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments


class DsArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                type=ParameterType.ChooseOne,
                choices=[
                    "connect",
                    "query",
                    "disconnect",
                ],
                description="Plugin subcommand (prefer ds-connect, ds-query, ds-disconnect)",
                default_value="query",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    ),
                ],
            ),
            CommandParameter(
                name="username",
                cli_name="username",
                display_name="User Name",
                type=ParameterType.String,
                description="Username to bind with",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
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
                    ),
                ],
            ),
            CommandParameter(
                name="domain",
                cli_name="domain",
                display_name="Domain",
                type=ParameterType.String,
                description="The target domain",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="ldapfilter",
                cli_name="ldapfilter",
                display_name="Ldap Filter",
                type=ParameterType.String,
                description="(Optional) LdapFilter to query against",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="objectcategory",
                cli_name="objectcategory",
                display_name="Object Category",
                type=ParameterType.ChooseOne,
                choices=[
                    "user",
                    "group",
                    "ou",
                    "computer",
                    "trust",
                    "*",
                ],
                description="Object to query against",
                default_value="*",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
            CommandParameter(
                name="searchbase",
                cli_name="searchbase",
                display_name="Search Base",
                type=ParameterType.String,
                description="(Optional) The searchbase to perform the query against",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="server",
                cli_name="server",
                display_name="Server",
                type=ParameterType.String,
                description="(Optional) The server to bind against (optionally host:port, e.g. dc01.corp.local:636 for LDAPS)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="properties",
                cli_name="properties",
                display_name="Properties",
                type=ParameterType.String,
                description="(Optional) Properties to return (comma separated or the word 'all')",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class DsCommand(CommandBase):
    cmd = "ds"
    needs_admin = False
    help_cmd = """
    Prefer the dedicated commands: ds-connect, ds-query, ds-disconnect

    ds connect [-username <user>] [-password <password>] [-domain <domain>] [-server <server>]
    ds query [ldapfilter] [objectcategory] [-properties <all or comma separated list>] [-searchbase <searchbase>]
    ds disconnect
    """
    description = "Run an LDAP Query against a Domain Controller"
    version = 1
    author = "@checkymander"
    argument_class = DsArguments
    browser_script = BrowserScript(script_name="ds", author="@checkymander")
    attackmapping = ["T1087.002", "T1069.002"]
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        action = (taskData.args.get_arg("action") or "").strip().lower()
        if action == "connect":
            server = (taskData.args.get_arg("server") or "").strip()
            domain = (taskData.args.get_arg("domain") or "").strip()
            target = server or domain or "current domain"
            username = (taskData.args.get_arg("username") or "").strip()
            password = taskData.args.get_arg("password") or ""
            if bool(username) != bool(password):
                raise ValueError("Both username and password must be specified when providing credentials.")
            display = f"connect {target} as {username}" if username else f"connect {target}"
        elif action == "query":
            category = taskData.args.get_arg("objectcategory") or "*"
            ldap_filter = (taskData.args.get_arg("ldapfilter") or "").strip()
            display = f"query category={category}" + (f" filter={ldap_filter}" if ldap_filter else "")
        else:
            display = action

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
