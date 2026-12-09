using Altinn.DialogportenAdapter.WebApi.Features.Command.Sync;
using Altinn.DialogportenAdapter.WebApi.Infrastructure.Dialogporten;
using AwesomeAssertions;

namespace Altinn.DialogportenAdapter.Unit.Tests.Features.Command.Sync;

public class SyncInstanceToDialogServiceTransmissionTest
{
    private static readonly Guid TransmissionId = Guid.Parse("019bd57e-ce5e-74ed-8130-3a1ac8af3d91");
    private static readonly Guid FormAttachmentId = Guid.Parse("019bd5eb-62e2-711d-b79f-835d26cd1a58");
    private static readonly Guid PdfAttachmentId = Guid.Parse("019bd5eb-62e2-711d-b79f-835d26cd1a59");

    [Fact(DisplayName = "Given a receipt added to a transmission, only its attachments change and the rest stays as Dialogporten has it")]
    public void TransmissionsWithChangedAttachments_AttachmentAdded_KeepsTheRestOfTheExistingTransmission()
    {
        var existing = Transmission(FormAttachmentId);
        existing.AuthorizationAttribute = "urn:altinn:subresource:restricted";
        existing.ExtendedType = "urn:example:corrected";
        var computed = Transmission(FormAttachmentId, PdfAttachmentId);

        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(computed), Dialog(existing));

        var transmission = changed.Should().ContainSingle().Subject;
        transmission.AuthorizationAttribute.Should().Be("urn:altinn:subresource:restricted");
        transmission.ExtendedType.Should().Be("urn:example:corrected");
        transmission.Attachments.Select(x => x.Id).Should().Equal(FormAttachmentId, PdfAttachmentId);
    }

    [Fact(DisplayName = "Given a receipt that replaces a form in a transmission, the transmission is updated although the count is the same")]
    public void TransmissionsWithChangedAttachments_AttachmentReplaced_UpdatesTransmission()
    {
        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(Transmission(PdfAttachmentId)), Dialog(Transmission(FormAttachmentId)));

        changed.Should().ContainSingle().Which.Attachments.Select(x => x.Id).Should().Equal(PdfAttachmentId);
    }

    [Fact(DisplayName = "Given the same attachments in another order, no transmission is updated")]
    public void TransmissionsWithChangedAttachments_SameAttachments_UpdatesNothing()
    {
        var changed = SyncInstanceToDialogService.TransmissionsWithChangedAttachments(
            Dialog(Transmission(PdfAttachmentId, FormAttachmentId)),
            Dialog(Transmission(FormAttachmentId, PdfAttachmentId)));

        changed.Should().BeEmpty();
    }

    private static DialogDto Dialog(TransmissionDto transmission) => new() { Transmissions = [transmission] };

    private static TransmissionDto Transmission(params Guid[] attachmentIds) => new()
    {
        Id = TransmissionId,
        Attachments = attachmentIds.Select(id => new TransmissionAttachmentDto { Id = id }).ToList()
    };
}
