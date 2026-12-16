
import json
from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
from .athena_utils.path_utilities import build_file_path, parse_file_path

class RmArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="Path",
                display_name="Directory of File",
                type=ParameterType.String,
                description="The full path of the file to remove on the specified host",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                    ),
                ]),       
            CommandParameter(
                name="host",
                cli_name="Host",
                display_name="Host",
                type=ParameterType.String,
                description="Computer from which to remove the file.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                    ),
                ]),
        ]

    async def parse_arguments(self):
        if len(self.raw_command_line) > 0:
            if self.raw_command_line[0] == "{":
                temp_json = json.loads(self.raw_command_line)
                self.add_arg("path", temp_json.get("path", ""))
                self.add_arg("host", temp_json.get("host", ""))
                if "file" in temp_json:  # This means it likely came from the file browser
                    self.add_arg("file", temp_json["file"])
            else:
                host, folder_path, file_name = parse_file_path(self.raw_command_line)
                combined_path = build_file_path(None, folder_path, file_name)
                self.add_arg("path", combined_path)
                self.add_arg("host", host)

class RmCommand(CommandBase):
    cmd = "rm"
    needs_admin = False
    help_cmd = "rm [path]"
    description = "Remove a file"
    version = 1
    supported_ui_features = ["file_browser:remove"]
    author = "@checkymander"
    attackmapping = ["T1070.004", "T1565"]
    argument_class = RmArguments
    attributes = CommandAttributes(
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        host = taskData.args.get_arg("host")
        response.DisplayParams = "-Path {}".format(taskData.args.get_arg("path"))
        if host:
            response.DisplayParams += " -Host {}".format(host)
        else:
            taskData.args.remove_arg("host")
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass