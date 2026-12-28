from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.plugin_utilities import SubtaskCommandBase, default_ldap_completion_callback


class DsQueryArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="ldapfilter",
                cli_name="ldapfilter",
                display_name="LDAP Filter",
                type=ParameterType.String,
                description="(Optional) LDAP filter to query against",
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
                description="Object category to query against",
                default_value="*",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="searchbase",
                cli_name="searchbase",
                display_name="Search Base",
                type=ParameterType.String,
                description="(Optional) Search base DN to query under",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
            CommandParameter(
                name="properties",
                cli_name="properties",
                display_name="Properties",
                type=ParameterType.String,
                description="(Optional) Properties to return (comma separated or 'all')",
                default_value="",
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
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class DsQueryCommand(SubtaskCommandBase):
    cmd = "ds-query"
    needs_admin = False
    script_only = True
    help_cmd = """
    ds-query [ldapfilter] [objectcategory] [-properties <all or comma separated list>] [-searchbase <searchbase>]
    ds-query -objectcategory user -ldapfilter "(adminCount=1)" -properties samaccountname,memberof
    """
    description = "Run an LDAP query against a connected Domain Controller"
    version = 1
    author = "@checkymander"
    argument_class = DsQueryArguments
    browser_script = BrowserScript(script_name="ds", author="@checkymander")
    attackmapping = ["T1087.002", "T1069.002"]
    attributes = CommandAttributes(
        load_only=True,
    )
    completion_functions = {"command_callback": default_ldap_completion_callback}

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        object_category = taskData.args.get_arg("objectcategory") or "*"
        ldap_filter = (taskData.args.get_arg("ldapfilter") or "").strip()
        search_base = (taskData.args.get_arg("searchbase") or "").strip()
        properties = (taskData.args.get_arg("properties") or "").strip()

        parts = [f"category={object_category}"]
        if ldap_filter:
            parts.append(f"filter={ldap_filter}")
        if search_base:
            parts.append(f"base={search_base}")
        if properties:
            parts.append(f"props={properties}")

        return await self.create_subtask(
            taskData,
            command_name="ds",
            callback_name="command_callback",
            display_params=" ".join(parts),
            params={
                "action": "query",
                "objectcategory": object_category,
                "ldapfilter": ldap_filter,
                "searchbase": search_base,
                "properties": properties,
            },
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
