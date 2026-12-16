import json
from mythic_container.MythicCommandBase import *  # import the basics
from mythic_container.MythicRPC import *
from .athena_utils.path_utilities import build_file_path, parse_file_path

class DownloadArguments(TaskArguments):

    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="path",
                display_name="Path to file to download.",
                type=ParameterType.String,
                description="File to download.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0
                    )
                ]),
            CommandParameter(
                name="host",
                cli_name="host",
                display_name="Host",
                type=ParameterType.String,
                description="File to download.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1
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
                
class DownloadCommand(CommandBase):
    cmd = "download"
    needs_admin = False
    help_cmd = "download [path/to/file]"
    description = "Download a file off the target system."
    version = 1
    supported_ui_features = ["file_browser:download"]
    author = "@checkymander"
    argument_class = DownloadArguments
    attackmapping = ["T1020", "T1030", "T1041"]
    browser_script = BrowserScript(script_name="download", author="@its_a_feature_")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )

        response.DisplayParams = taskData.args.get_arg("file")
        # if taskData.args.get_arg("host"):
        #     response.DisplayParams = "-Host {} -Path {}".format(taskData.args.get_arg("host"), taskData.args.get_arg("file"))
        # else:
        #     response.DisplayParams = "-Path {}".format(taskData.args.get_arg("file"))
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass