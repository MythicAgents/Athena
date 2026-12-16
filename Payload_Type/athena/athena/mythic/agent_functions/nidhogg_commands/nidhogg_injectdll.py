from mythic_container.MythicCommandBase import *
from ..athena_utils.plugin_utilities import NidhoggCommandBase

class NidhoggInjectDllArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                type=ParameterType.String,
                description="The path to the dll to inject",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="id",
                type=ParameterType.Number,
                description="The Process ID to inject",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        )
                    ],
            )
        ]

    async def parse_arguments(self):
        if len(self.command_line) > 0:
            if self.command_line[0] == "{":
                self.load_args_from_json_string(self.command_line)

class NidhoggInjectDllCommand(NidhoggCommandBase):
    cmd = "nidhogg-injectdll"
    needs_admin = False
    help_cmd = """nidhogg-injectdll -path C:\\path\\to\\dll -id 1234"""
    description = "Inject a DLL into a process"
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@idov31"
    argument_class = NidhoggInjectDllArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_nidhogg(
            taskData,
            "injectdll",
            {
                "path": taskData.args.get_arg("path"),
                "id": taskData.args.get_arg("id"),
            },
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass