from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class WmiQueryArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="query",
                type=ParameterType.String,
                description="The query to execute",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="The hostname to run the query on",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        )
                    ],
            ),
            CommandParameter(
                name="namespace",
                type=ParameterType.String,
                description="The namespace to query",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        )
                    ],
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("query", "hostname", "namespace"),
            require_args=True,
            usage="wmi-query -query <query> [-hostname <host>] [-namespace <namespace>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class WmiQueryCommand(CoffCommandBase):
    cmd = "wmi-query"
    needs_admin = False
    help_cmd = """
Summary: This command runs a general WMI query on either a local or remote machine and displays the results in a comma separated table.
Usage:   wmi-query -query <query> -namespace <namespace> [-hostname <host>]
		 query		- The query to run. The query should be in WQL.
		 hostname	   - Optional. Specifies the remote system to connect to. Do
						not include or use '.' to indicate the command should
						be run on the local system.
		 namespace	- Optional. Specifies the namespace to connect to. This
						defaults to root\\cimv2 if not specified.
Note:	You must have a valid login token for the system specified if not local.

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Situational-Awareness-BOF/
    """
    description = "This command runs a general WMI query on either a local or remote machine and displays the results in a comma separated table."
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = WmiQueryArguments
    attackmapping = ["T1047"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        hostname = taskData.args.get_arg("hostname") or "."
        namespace = taskData.args.get_arg("namespace") or "root\\cimv2"
        query = taskData.args.get_arg("query")

        return await self.dispatch_bof(
            taskData,
            "trusted_sec_bofs/wmi_query",
            "wmi_query.{arch}.o",
            encoded_args=[
                generateWString(hostname),
                generateWString(namespace),
                generateWString(query),
            ],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass