using Flow.Infrastructure.Repositories;
using Xunit;

namespace Flow.Infrastructure.Tests.Ai;

public sealed class DiagramKnowledgeTests
{
    private const string Nodes = """
        <mxCell id="review" vertex="1" value="Проверка" />
        <mxCell id="closed" vertex="1" value="Закрыта" />
        """;
    private const string Link = """<mxCell id="finish" edge="1" source="review" target="closed" value="2" />""";
    private static string Model(string cells) => $"<mxGraphModel><root>{cells}</root></mxGraphModel>";

    [Fact]
    public void Reads_Transitions_With_Page_Ids_Frequencies_And_Forward_References()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <mxfile>
              <diagram id="returns" name="Возврат заказа">
                <mxGraphModel>
                  <root>
                    <mxCell id="0" />
                    <mxCell id="1" parent="0" />
                    <mxCell id="lane" vertex="1" style="swimlane;horizontal=1;" value="Оператор" />
                    <mxCell id="start" edge="1" source="request" target="review" value="3">
                      <mxGeometry relative="1" as="geometry">
                        <Array as="points"><mxPoint x="1" y="2" /></Array>
                      </mxGeometry>
                    </mxCell>
                    <mxCell id="request" vertex="1" value="Новая" />
                    <mxCell id="review" vertex="1" value="Проверка" parent="lane" style="rhombus;" />
                    <mxCell id="clarify" vertex="1" value="Уточнение" />
                    <mxCell id="closed" vertex="1" value="Закрыта" />
                    <mxCell id="finish" edge="1" source="review" target="closed" value="2" />
                    <mxCell id="question" edge="1" source="review" target="clarify" value="2" />
                    <mxCell id="reply" edge="1" source="clarify" target="review" value="1" />
                  </root>
                </mxGraphModel>
              </diagram>
            </mxfile>
            """;

        var sections = DiagramKnowledge.Sections(xml);
        Assert.Equal(4, sections.Count);
        Assert.All(sections, section => Assert.StartsWith("Страница [returns], ребро [", section));
        Assert.Equal("Страница [returns], ребро [finish] · Возврат заказа\nПроверка [review] → Закрыта [closed] (2)", sections[1]);
        Assert.EndsWith("Новая [request] → Проверка [review] (3)", sections[0]);
        Assert.EndsWith("Проверка [review] → Уточнение [clarify] (2)", sections[2]);
        Assert.EndsWith("Уточнение [clarify] → Проверка [review] (1)", sections[3]);
    }

    [Fact]
    public void Bare_Model_Normalizes_Label_Lines_And_Ignores_Unconnected_Notes()
    {
        var note = $"""<mxCell id="note" vertex="1" value="{new string('x', 310)}" />""";
        var cells = Nodes.Replace("Проверка", "A &amp; B&#10; C") + Link + note;
        var section = Assert.Single(DiagramKnowledge.Sections("\uFEFF" + Model(cells)));
        Assert.Equal("Страница [1], ребро [finish]\nA & B C [review] → Закрыта [closed] (2)", section);
    }

    [Theory]
    [InlineData("<!DOCTYPE mxGraphModel>")]
    [InlineData("<!DOCTYPE mxGraphModel SYSTEM 'urn:test'>")]
    [InlineData("<!DOCTYPE mxGraphModel [<!ENTITY flag 'test'>]>")]
    [InlineData("<?xml-stylesheet type='text/xsl' href='urn:test'?>")]
    public void Rejects_External_Or_Inline_Definitions(string prefix) =>
        Assert.Empty(DiagramKnowledge.Sections(prefix + Model(Nodes + Link)));

    [Fact]
    public void Rejects_Malformed_Compressed_Wrapped_And_Multiple_Pages()
    {
        var model = Model(Nodes + Link);
        var page = $"<diagram>{model}</diagram>";
        Assert.Empty(DiagramKnowledge.Sections(model[..^1]));
        Assert.Empty(DiagramKnowledge.Sections("<mxfile><diagram>SGVsbG8=</diagram></mxfile>"));
        Assert.Empty(DiagramKnowledge.Sections($"<mxfile>{page}{page}</mxfile>"));
        Assert.Empty(DiagramKnowledge.Sections($"<diagram>{model}{model}</diagram>"));
        Assert.Empty(DiagramKnowledge.Sections($"<html>{model}</html>"));
        Assert.Empty(DiagramKnowledge.Sections(Model(Nodes + Link + "<panel />")));
        Assert.Empty(DiagramKnowledge.Sections(Model(Nodes + Link + "<xi:include xmlns:xi='urn:test' href='urn:test' />")));
    }

    [Theory]
    [InlineData("<mxCell />")]
    [InlineData("<mxCell id='review' />")]
    [InlineData("<mxCell id='finish' vertex='1' />")]
    [InlineData("<mxCell id='extra'><mxCell id='nested'/></mxCell>")]
    [InlineData("<mxCell id='extra' edge='1' source='ghost' target='closed' />")]
    [InlineData("<mxCell id='extra' edge='1' source='review' />")]
    [InlineData("<mxCell id='extra' vertex='1' edge='1' source='review' target='closed' />")]
    [InlineData("<mxCell id='extra' edge='1' source='review' target='finish' />")]
    [InlineData("<mxCell id='extra' edge='1' source='review' target='closed' value='&lt;img/&gt;' />")]
    public void Invalid_Cell_Invalidates_Previous_Valid_Transitions(string cell) =>
        Assert.Empty(DiagramKnowledge.Sections(Model(Nodes + Link + cell)));

    [Fact]
    public void Only_Explicit_Edges_Between_Lanes_Are_Reported()
    {
        const string cells = """
            <mxCell id="app" vertex="1" style="swimlane;startSize=28;" value="Приложение" />
            <mxCell id="infra" vertex="1" style="shape=swimlane;" value="Хранилище" />
            <mxCell id="unlinked" vertex="1" style="swimlane;" value="Другая дорожка" />
            <mxCell id="e17" edge="1" source="app" target="infra" value="EF Core" />
            """;
        var transition = Assert.Single(DiagramKnowledge.Sections(Model(cells + Nodes)));
        Assert.Equal("Страница [1], ребро [e17]\nПриложение [app] → Хранилище [infra] (EF Core)", transition);
        Assert.Empty(DiagramKnowledge.Sections(Model(cells.Replace("id=\"app\" vertex=\"1\"", "id=\"app\""))));
    }

    [Fact]
    public void Rejects_Oversized_Or_Unsafe_Endpoints_Even_For_Lanes()
    {
        var cells = Nodes + Link;
        Assert.Empty(DiagramKnowledge.Sections(Model(cells.Replace("Проверка", new string('x', 121)))));
        Assert.Empty(DiagramKnowledge.Sections(Model(cells.Replace("review", new string('r', 121)))));
        Assert.Empty(DiagramKnowledge.Sections(Model(cells.Replace("Закрыта", "&lt;script&gt;"))));
        var lanes = cells.Replace("vertex=", "style='shape=swimlane;' vertex=");
        Assert.Empty(DiagramKnowledge.Sections(Model(lanes.Replace("Проверка", new string('x', 121)))));
        Assert.Empty(DiagramKnowledge.Sections(Model(lanes.Replace("Закрыта", "&lt;script&gt;"))));
    }

    [Fact]
    public void Enforces_Utf8_Size_Cell_And_Result_Limits_And_Checks_All_References()
    {
        var edges = Enumerable.Range(0, 1998).Select(i => Link.Replace("finish", $"e{i}")).ToArray();
        var cells = Nodes + string.Concat(edges);
        Assert.Equal(250, DiagramKnowledge.Sections(Model(cells)).Count);
        Assert.Empty(DiagramKnowledge.Sections(Model(cells + Link)));
        edges[^1] = edges[^1].Replace("review", "unknown");
        Assert.Empty(DiagramKnowledge.Sections(Model(Nodes + string.Concat(edges))));
        var padded = Model(Nodes + Link + $"<!--{new string('я', 524288)}-->");
        Assert.Empty(DiagramKnowledge.Sections(padded));
    }
}
