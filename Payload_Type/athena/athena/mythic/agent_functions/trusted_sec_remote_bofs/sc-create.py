from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generate16bitInt, generateString
from ..athena_utils.cli_parser import parse_cli_arguments

_VALID_ERROR_MODES = frozenset({0, 1, 2, 3})
_VALID_START_MODES = frozenset({2, 3, 4})


def _validate_mode(value, valid_values: frozenset[int], name: str) -> int:
    if value is None or isinstance(value, (bool, float)):
        raise ValueError(f"Invalid {name}. Must be one of {sorted(valid_values)}.")
    try:
        parsed = int(value.strip()) if isinstance(value, str) else int(value)
    except (TypeError, ValueError) as exc:
        raise ValueError(f"Invalid {name}. Must be one of {sorted(valid_values)}.") from exc
    if parsed not in valid_values:
        raise ValueError(f"Invalid {name}. Must be one of {sorted(valid_values)}.")
    return parsed


class ScCreateArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="servicename",
                type=ParameterType.String,
                description="Required. The name of the service to create.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="displayname",
                type=ParameterType.String,
                description="Required. The display name of the service.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="binpath",
                type=ParameterType.String,
                description="Required. The binary path of the service to execute.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="description",
                type=ParameterType.String,
                description="Required. The description of the service.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=3,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="errormode",
                type=ParameterType.Number,
                description="Required. The error mode of the service. (0 = ignore errors, 1 = normal errors, 2 = severe errors, 3 = critical errors)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=4,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="startmode",
                type=ParameterType.Number,
                description="Required. The start mode for the service. (2 = auto start, 3 = demand start, 4 = disabled)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=5,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="Optional. The target system (local system if not specified)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=6,
                        required=False,
                        )
                    ],
            )
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("servicename", "displayname", "binpath", "description", "errormode", "startmode", "hostname"),
            require_args=True,
            usage='sc-create -servicename <name> -displayname "<display>" -binpath <path> -description "<desc>" -errormode <0-3> -startmode <2-4> [-hostname <host>]',
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class ScCreateCommand(CoffCommandBase):
    cmd = "sc-create"
    needs_admin = False
    help_cmd = """
Summary: This command creates a service on the target host.
Usage:   sc-create -servicename myService -displayname "Run the Jewels" -description "runnit fast" -binpath C:\\Users\\checkymander\\Desktop\\malware.exe -errormode 0 -startmode 2 -hostname GAIA-DC
         servicename      Required. The name of the service to create.
         displayname  Required. The display name of the service.
         binpath      Required. The binary path of the service to execute.
         description  Required. The description of the service.
         errormode    Required. The error mode of the service. The valid 
                      options are:
                        0 - ignore errors
                        1 - nomral logging
                        2 - log severe errors
                        3 - log critical errors
         startmode    Required. The start mode for the service. The valid
                      options are:
                        2 - auto start
                        3 - on demand start
                        4 - disabled
         hostname     Optional. The host to connect to and run the commnad on. The
                      local system is targeted if a HOSTNAME is not specified.

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF
    """
    description = """This command creates a service on the target host."""
    version = 1
    script_only = True
    supported_ui_features = ["T1543.003"]
    author = "@TrustedSec"
    argument_class = ScCreateArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        errormode = _validate_mode(taskData.args.get_arg("errormode"), _VALID_ERROR_MODES, "errormode")
        startmode = _validate_mode(taskData.args.get_arg("startmode"), _VALID_START_MODES, "startmode")

        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/sc_create",
            "sc_create.{arch}.o",
            encoded_args=[
                generateString(taskData.args.get_arg("hostname") or ""),
                generateString(taskData.args.get_arg("servicename")),
                generateString(taskData.args.get_arg("binpath")),
                generateString(taskData.args.get_arg("displayname")),
                generateString(taskData.args.get_arg("description")),
                generate16bitInt(errormode),
                generate16bitInt(startmode),
            ],
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass

