using Newtonsoft.Json;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Server.Tests.Protocol;

public class InstanceInfoTests
{
    private const string Json =
        """{"instanceId":"abc","projectPath":"C:/Проект","unityVersion":"6000.3.10f1","pid":7,"port":5000,"token":"t","state":"Ready"}""";

    [Fact]
    public void File_of_an_editor_is_read_and_written_the_same()
    {
        var info = InstanceInfo.FromJson(Json);

        Assert.Equal("C:/Проект", info.ProjectPath);
        Assert.Equal(5000, info.Port);
        Assert.Equal(EditorState.Ready, info.State);
        Assert.Equal(Json, info.ToJson());
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"instanceId\":\"abc\"}")]
    [InlineData("{\"instanceId\":\"abc\",\"pid\"")]
    public void Broken_file_is_reported_with_one_type_of_exception(string json)
    {
        Assert.ThrowsAny<JsonException>(() => InstanceInfo.FromJson(json));
    }
}
