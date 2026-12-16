from mythic_container.MythicCommandBase import *
from ..athena_utils.plugin_utilities import NidhoggCommandBase

class NidhoggProtectRegistryKeyArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                type=ParameterType.String,
                description="The registry key path to protect",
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
            else:
                self.add_arg("path", self.command_line)
        else:
            raise ValueError("Missing arguments")

class NidhoggProtectRegistryKeyCommand(NidhoggCommandBase):
    cmd = "nidhogg-protectregistrykey"
    needs_admin = False
    help_cmd = """nidhogg-protectregistrykey HKLM\\software\\microsoft\\windows\\currentversion\\run\\test"""
    description = "Protects a registry key from being deleted"
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@idov31"
    argument_class = NidhoggProtectRegistryKeyArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_nidhogg(
            taskData,
            "protectregistrykey",
            {
                "path": taskData.args.get_arg("path"),
            },
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass