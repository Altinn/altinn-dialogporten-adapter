using System.Text.Json;
using Altinn.DialogportenAdapter.WebApi.Common.Extensions;
using Altinn.DialogportenAdapter.WebApi.Features.Command.Sync;
using Altinn.DialogportenAdapter.WebApi.Infrastructure.Dialogporten;
using AwesomeAssertions;
using Refit;

namespace Altinn.DialogportenAdapter.Unit.Tests.Features.Command.Sync;

public class SyncInstanceToDialogServiceTransmissionTest
{
    private const string InstanceId = "51441547/26cbe3f0-355d-4459-b085-7edaa899b6ba";
    private static readonly Guid TransmissionId = Guid.Parse("019bd57e-ce5e-74ed-8130-3a1ac8af3d91");
    private static readonly Guid FormElementId = Guid.Parse("7b1c3f43-36a9-4d3c-8f43-6b7d1d1e2a01");
    private static readonly Guid PdfElementId = Guid.Parse("7b1c3f43-36a9-4d3c-8f43-6b7d1d1e2a02");

    private static readonly JsonSerializerOptions RefitJson =
        SystemTextJsonContentSerializer.GetDefaultJsonSerializerOptions();

    [Fact(DisplayName = "Given a receipt added to a transmission, the update sends back what Dialogporten has for the rest of it")]
    public void TransmissionsWithChangedAttachments_AttachmentAdded_SendsBackTheStoredTransmission()
    {
        var stored = Read($$"""
            {
              "id": "{{TransmissionId}}",
              "idempotentKey": "submission-1",
              "authorizationAttribute": null,
              "authorizationContext": { "action": "read", "parties": [], "dialogPartyChecks": [], "unauthorizedPresentation": "Disabled" },
              "extendedType": "urn:example:corrected",
              "externalReference": "case-42",
              "type": "Submission",
              "sender": { "actorType": "PartyRepresentative", "actorId": "urn:altinn:person:identifier-no:12018212345", "actorName": "Ola Nordmann" },
              "content": { "title": { "value": [{ "languageCode": "nb", "value": "Innsending #1" }], "mediaType": "text/plain" } },
              "isOpened": true,
              "attachments": [{
                "id": "{{Guid.CreateVersion7()}}",
                "displayName": [{ "languageCode": "nb", "value": "skjema.xml" }],
                "name": "model",
                "expiresAt": "2030-01-01T00:00:00+00:00",
                "authorizationContext": { "action": "read", "parties": [], "dialogPartyChecks": [], "unauthorizedPresentation": "Disabled" },
                "isAuthorized": true,
                "urls": [{ "id": "{{Guid.CreateVersion7()}}", "url": "{{DataUrl(FormElementId)}}", "mediaType": "application/xml", "consumerType": "Api" }]
              }],
              "navigationalActions": [{
                "id": "{{Guid.CreateVersion7()}}",
                "title": [{ "languageCode": "nb", "value": "Se saken" }],
                "url": "https://example.com/case/42",
                "isAuthorized": true
              }]
            }
            """);
        var computed = Transmission(Attachment(FormElementId), Attachment(PdfElementId));

        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(computed), Dialog(stored), InstanceId);

        var sent = JsonSerializer.SerializeToNode(changed.Should().ContainSingle().Subject, RefitJson)!;
        sent["idempotentKey"]!.GetValue<string>().Should().Be("submission-1");
        sent["externalReference"]!.GetValue<string>().Should().Be("case-42");
        sent["extendedType"]!.GetValue<string>().Should().Be("urn:example:corrected");
        sent["authorizationContext"]!["action"]!.GetValue<string>().Should().Be("read");
        sent["navigationalActions"]!.AsArray().Should().ContainSingle();
        sent["navigationalActions"]![0]!["isAuthorized"].Should().BeNull();
        sent["isOpened"].Should().BeNull();

        var attachments = sent["attachments"]!.AsArray();
        attachments.Should().HaveCount(2);
        attachments[0]!["id"]!.GetValue<Guid>().Should().Be(stored.Attachments[0].Id!.Value);
        attachments[0]!["authorizationContext"]!["action"]!.GetValue<string>().Should().Be("read");
        attachments[0]!["expiresAt"].Should().NotBeNull();
        attachments[0]!["isAuthorized"].Should().BeNull();
        attachments[1]!["id"]!.GetValue<Guid>().Should().Be(computed.Attachments[1].Id!.Value);
    }

    [Fact(DisplayName = "Given a sender Dialogporten returns with both id and name, the update sends the id alone")]
    public void TransmissionsWithChangedAttachments_SenderWithIdAndName_SendsIdAlone()
    {
        var stored = Transmission(Attachment(FormElementId));
        stored.Sender = new ActorDto
        {
            ActorType = ActorType.PartyRepresentative,
            ActorId = "urn:altinn:organization:identifier-no:991825827",
            ActorName = "Example AS"
        };

        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(Transmission(Attachment(FormElementId), Attachment(PdfElementId))), Dialog(stored), InstanceId);

        var sender = changed.Should().ContainSingle().Subject.Sender;
        sender.ActorId.Should().Be("urn:altinn:organization:identifier-no:991825827");
        sender.ActorName.Should().BeNull();
    }

    [Fact(DisplayName = "Given a receipt that replaces a form in a transmission, the transmission is updated although the count is the same")]
    public void TransmissionsWithChangedAttachments_AttachmentReplaced_UpdatesTransmission()
    {
        var pdf = Attachment(PdfElementId);

        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(Transmission(pdf)), Dialog(Transmission(Attachment(FormElementId))), InstanceId);

        changed.Should().ContainSingle().Which.Attachments.Should().Equal(pdf);
    }

    [Fact(DisplayName = "Given the same data elements in another order or under other attachment ids, no transmission is updated")]
    public void TransmissionsWithChangedAttachments_SameDataElements_UpdatesNothing()
    {
        var stored = Transmission(
            Attachment(FormElementId, attachmentId: Guid.CreateVersion7()),
            Attachment(PdfElementId, attachmentId: Guid.CreateVersion7(), portal: true));

        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(Transmission(Attachment(PdfElementId), Attachment(FormElementId))), Dialog(stored), InstanceId);

        changed.Should().BeEmpty();
    }

    [Fact(DisplayName = "Given an attachment the service owner added, it is neither counted nor removed")]
    public void TransmissionsWithChangedAttachments_ServiceOwnerAttachment_IsKept()
    {
        var ownerAttachment = new TransmissionAttachmentDto
        {
            Id = Guid.CreateVersion7(),
            Name = "correction",
            Urls = [new() { Url = "https://example.com/documents/correction.pdf" }]
        };
        var pdf = Attachment(PdfElementId);

        var unchanged = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(Transmission(Attachment(FormElementId))),
            Dialog(Transmission(Attachment(FormElementId), ownerAttachment)), InstanceId);
        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(Transmission(pdf)), Dialog(Transmission(ownerAttachment)), InstanceId);

        unchanged.Should().BeEmpty();
        changed.Should().ContainSingle().Which.Attachments.Should().Equal(pdf, ownerAttachment);
    }

    private static TransmissionDto Read(string json) => JsonSerializer.Deserialize<TransmissionDto>(json, RefitJson)!;

    private static DialogDto Dialog(TransmissionDto transmission) => new() { Transmissions = [transmission] };

    private static TransmissionDto Transmission(params TransmissionAttachmentDto[] attachments) => new()
    {
        Id = TransmissionId,
        Sender = new ActorDto { ActorType = ActorType.ServiceOwner },
        Attachments = attachments.ToList()
    };

    private static TransmissionAttachmentDto Attachment(Guid dataElementId, Guid? attachmentId = null, bool portal = false) => new()
    {
        Id = attachmentId ?? TransmissionId.CreateDeterministicSubUuidV7(dataElementId.ToString()),
        Urls =
        [
            new()
            {
                Url = portal
                    ? "https://platform.at22.altinn.cloud/authentication/api/v1/authentication?goto="
                      + Uri.EscapeDataString(DataUrl(dataElementId) + "?dontChooseReportee=true")
                    : DataUrl(dataElementId)
            }
        ]
    };

    private static string DataUrl(Guid dataElementId) =>
        $"https://platform.at22.altinn.cloud/storage/api/v1/instances/{InstanceId}/data/{dataElementId}";
}
