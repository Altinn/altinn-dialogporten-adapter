using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using Altinn.DialogportenAdapter.Contracts;
using Altinn.DialogportenAdapter.WebApi.Common;
using Altinn.DialogportenAdapter.WebApi.Common.Exceptions;
using Altinn.DialogportenAdapter.WebApi.Common.Extensions;
using Altinn.DialogportenAdapter.WebApi.Infrastructure.AltinnCdn;
using Altinn.DialogportenAdapter.WebApi.Infrastructure.Dialogporten;
using Altinn.DialogportenAdapter.WebApi.Infrastructure.Storage;
using Altinn.Platform.Storage.Interface.Models;
using Constants = Altinn.DialogportenAdapter.WebApi.Common.Constants;

namespace Altinn.DialogportenAdapter.WebApi.Features.Command.Sync;

public interface ISyncInstanceToDialogService
{
    Task Sync(SyncInstanceCommand dto, CancellationToken cancellationToken = default);
}

internal sealed partial class SyncInstanceToDialogService : ISyncInstanceToDialogService
{
    private readonly IStorageApi _storageApi;
    private readonly IDialogportenApi _dialogportenApi;
    private readonly IAltinnCdnRepository _altinnCdnRepository;
    private readonly StorageDialogportenDataMerger _dataMerger;
    private readonly IApplicationRepository _applicationRepository;
    private readonly ILogger<SyncInstanceToDialogService> _logger;

    public SyncInstanceToDialogService(
        IStorageApi storageApi,
        IDialogportenApi dialogportenApi,
        IAltinnCdnRepository altinnCdnRepository,
        StorageDialogportenDataMerger dataMerger,
        IApplicationRepository applicationRepository,
        ILogger<SyncInstanceToDialogService> logger)
    {
        _storageApi = storageApi ?? throw new ArgumentNullException(nameof(storageApi));
        _dialogportenApi = dialogportenApi ?? throw new ArgumentNullException(nameof(dialogportenApi));
        _altinnCdnRepository = altinnCdnRepository ?? throw new ArgumentNullException(nameof(altinnCdnRepository));
        _dataMerger = dataMerger ?? throw new ArgumentNullException(nameof(dataMerger));
        _applicationRepository = applicationRepository ?? throw new ArgumentNullException(nameof(applicationRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task Sync(SyncInstanceCommand dto, CancellationToken cancellationToken = default)
    {
        // To avoid performing requests needlessly, we attempt to load the app from cache first to see if
        // sync is disabled in which case we can skip the rest of the processing.
        var (isCached, cachedApp) =
            await _applicationRepository.TryGetApplicationIfCached(dto.AppId, cancellationToken);
        if (isCached && cachedApp is not null && cachedApp.GetSyncAdapterSettings().DisableSync)
        {
            return;
        }

        // Create a uuid7 from the instance id and created timestamp to use as dialog id
        var dialogId = dto.InstanceId.ToVersion7(dto.InstanceCreatedAt);

        // Fetch events, application, instance and existing dialog in parallel
        var (existingDialog, application, instance, events, orgs) = await (
            _dialogportenApi.Get(dialogId, cancellationToken).ContentOrDefault(),
            _applicationRepository.GetApplication(dto.AppId, cancellationToken),
            _storageApi.GetInstance(dto.PartyId, dto.InstanceId, cancellationToken).ContentOrDefault(),
            _storageApi.GetInstanceEvents(dto.PartyId, dto.InstanceId, Constants.SupportedEventTypes, cancellationToken).ContentOrDefault(),
            _altinnCdnRepository.GetAltinnOrgs(cancellationToken)
        );

        if (application.GetSyncAdapterSettings().EnableUserSuppliedDialogId)
        {
            if (instance is not null)
            {
                if (instance.DataValues is null
                 || !instance.DataValues.TryGetValue(Constants.InstanceDataValueDialogIdKey, out var userSuppliedDialogId))
                {
                    throw new UserSuppliedDialogIdNotFoundException(instance.Id);
                }

                if (!Guid.TryParse(userSuppliedDialogId, out dialogId)
                 || !dialogId.IsUuidV7WithTimestampInPast())
                {
                    LogInvalidUserSuppliedDialogIdWarning(dto.InstanceId);
                    return;
                }

                existingDialog = await _dialogportenApi.Get(dialogId, cancellationToken).ContentOrDefault();

                // Check if DialogId is already in use by someone else
                if (existingDialog?.ServiceOwnerContext != null)
                {
                    var storageLabels = existingDialog.ServiceOwnerContext.ServiceOwnerLabels.Where(x => x.Value.StartsWith("urn:altinn:integration:storage:", StringComparison.InvariantCulture));
                    if (storageLabels.Any(x => x.Value != $"urn:altinn:integration:storage:{instance.Id}"))
                    {
                        LogInvalidUserSuppliedDialogIdWarning(dto.InstanceId);
                        return;
                    }
                }
            }
            else
            {
                var dialogSearch = await _dialogportenApi.SearchByServiceOwnerLabels([$"urn:altinn:integration:storage:{dto.PartyId}/{dto.InstanceId}"], cancellationToken).ContentOrDefault();
                if (dialogSearch == null || dialogSearch.Items.Count != 1)
                {
                    LogNoOpWarning(dto.PartyId, dto.InstanceId, dto.InstanceCreatedAt, dto.IsMigration);
                    return;
                }
                existingDialog = dialogSearch.Items.First();
            }
        }


        if (instance is null && existingDialog is null)
        {
            LogNoOpWarning(dto.PartyId, dto.InstanceId, dto.InstanceCreatedAt, dto.IsMigration);
            return;
        }

        if (ShouldUpdateInstanceWithDialogId(instance, dialogId))
        {
            // Update the instance with the dialogId before we start to modify the dialog
            // This way we can keep track of which instances that have been attempted synced
            // to dialogporten even if the dialogporten api is down or we have a bug in the
            // sync process.
            await UpdateInstanceWithDialogId(dto, dialogId, cancellationToken);
        }

        if (BothIsDeleted(instance, existingDialog))
        {
            return;
        }

        var forceSilentUpsert = false;
        var shouldDeleteAfterCreate = false;
        if (InstanceSoftDeletedAndDialogNotExisting(instance, existingDialog))
        {
            LogCreateDialogInSoftDeleteState(instance!.Id);
            forceSilentUpsert = true;
            shouldDeleteAfterCreate = true;
        }

        var syncAdapterSettings = application.GetSyncAdapterSettings();
        if (syncAdapterSettings.DisableSync || IsDialogSyncDisabled(instance))
        {
            return;
        }

        if (ShouldPurgeDialog(instance, existingDialog))
        {
            if (syncAdapterSettings.DisableDelete) return;
            var response = await _dialogportenApi.Purge(
                dialogId,
                existingDialog.Revision!.Value,
                isSilentUpdate: dto.IsMigration,
                cancellationToken: cancellationToken
            );

            var problem = DpSimpleProblemDetails.FromFailedApiResponseIf(
                response,
                x => x.StatusCode == HttpStatusCode.NotFound
            );
            if (problem == null) return;

            throw new DialogNotFoundForPurgeException(dialogId, existingDialog.Revision.Value, problem.TraceId);
        }

        if (ShouldSoftDeleteDialog(instance, existingDialog))
        {
            if (syncAdapterSettings.DisableDelete) return;
            var response = await _dialogportenApi.Delete(
                dialogId,
                existingDialog.Revision!.Value,
                isSilentUpdate: dto.IsMigration,
                cancellationToken: cancellationToken);

            if (response.IsSuccessful) return;
            throw response.Error;
        }

        if (ShouldRestoreDialog(instance, existingDialog))
        {
            existingDialog.Revision = await RestoreDialog(dialogId,
                existingDialog.Revision!.Value,
                disableAltinnEvents: dto.IsMigration,
                cancellationToken);
            existingDialog.Deleted = false;
        }

        EnsureNotNull(application, instance, events);

        var applicationTexts = await _applicationRepository.GetApplicationTexts(dto.AppId, application.VersionId, cancellationToken);

        // Create or update the dialog with the fetched data
        var mergeDto = new MergeDto(
            dialogId,
            existingDialog,
            application,
            applicationTexts,
            instance,
            events,
            orgs,
            dto.IsMigration || forceSilentUpsert
        );
        var updatedDialog = await _dataMerger.Merge(mergeDto, cancellationToken);
        var revision = await UpsertDialog(updatedDialog, existingDialog, instance.Id, syncAdapterSettings, dto.IsMigration || forceSilentUpsert, cancellationToken);
        
        if (!syncAdapterSettings.DisableDelete && shouldDeleteAfterCreate && revision.HasValue)
        {
            var response = await _dialogportenApi.Delete(
                dialogId,
                revision.Value,
                isSilentUpdate: true,
                cancellationToken: cancellationToken);

            if (response.IsSuccessful) return;
            throw response.Error;
        }
    }

    private static void EnsureNotNull(
        [NotNull] Application? application,
        [NotNull] Instance? instance,
        [NotNull] InstanceEventList? events)
    {
        if (application is null || instance is null || events is null)
        {
            throw new UnreachableException(
                $"Application ({application is not null}), " +
                $"instance ({instance is not null}) " +
                $"and events ({events is not null}) " +
                $"should exist at this point.");
        }
    }

    private static bool ShouldSoftDeleteDialog([NotNullWhen(true)] Instance? instance, [NotNullWhen(true)] DialogDto? existingDialog)
    {
        return instance is { Status.IsSoftDeleted: true } && existingDialog is not null;
    }

    private static bool IsDialogSyncDisabled(Instance? instance)
    {
        return instance?.DataValues is not null
         && instance.DataValues.TryGetValue(Constants.InstanceDataValueDisableSyncKey, out var disableSyncString)
         && bool.TryParse(disableSyncString, out var disableSync)
         && disableSync;
    }

    private static bool BothIsDeleted(Instance? instance, DialogDto? existingDialog)
    {
        return BothIsHardDeleted(instance, existingDialog) || BothIsSoftDeleted(instance, existingDialog);
    }

    private static bool BothIsHardDeleted(Instance? instance, [NotNullWhen(false)] DialogDto? existingDialog)
    {
        return instance is null or { Status.IsHardDeleted: true } && existingDialog is null;
    }

    private static bool BothIsSoftDeleted([NotNullWhen(true)] Instance? instance, [NotNullWhen(true)] DialogDto? existingDialog)
    {
        return instance is { Status.IsSoftDeleted: true } && existingDialog is { Deleted: true };
    }

    private static bool ShouldRestoreDialog([NotNullWhen(true)] Instance? instance, [NotNullWhen(true)] DialogDto? existingDialog)
    {
        return instance is { Status.IsSoftDeleted: false } && existingDialog is { Deleted: true };
    }

    private static bool ShouldPurgeDialog(Instance? instance, [NotNullWhen(true)] DialogDto? existingDialog)
    {
        return instance is null or { Status.IsHardDeleted: true } && existingDialog is not null;
    }

    private static bool InstanceSoftDeletedAndDialogNotExisting(Instance? instance, DialogDto? existingDialog)
    {
        return instance is { Status.IsSoftDeleted: true } && existingDialog is null;
    }

    private static bool ShouldUpdateInstanceWithDialogId([NotNullWhen(true)] Instance? instance, Guid dialogId)
    {
        if (instance is null)
        {
            return false;
        }

        return instance.DataValues is null
         || !instance.DataValues.TryGetValue(Constants.InstanceDataValueDialogIdKey, out var dialogIdString)
         || !Guid.TryParse(dialogIdString, out var instanceDialogId)
         || instanceDialogId != dialogId;
    }

    private async Task<Guid?> UpsertDialog(
        DialogDto updated,
        DialogDto? existing,
        string instanceId,
        SyncAdapterSettings settings,
        bool isMigration,
        CancellationToken cancellationToken) =>
        existing is null
            ? await CreateDialog(updated, settings, isMigration, cancellationToken)
            : await UpdateDialog(updated, existing, instanceId, isMigration, cancellationToken);

    private async Task<Guid?> CreateDialog(
        DialogDto dto,
        SyncAdapterSettings settings,
        bool isMigration,
        CancellationToken cancellationToken)
    {
        if (settings.DisableCreate) return null;

        var createResult = await _dialogportenApi
            .Create(dto, isSilentUpdate: isMigration, cancellationToken: cancellationToken)
            .EnsureSuccess();

        return createResult.GetEtagHeader();
    }

    // PostgreSQL has a minimum time precision of 1 microsecond. To avoid issues with updates where the CreatedAt time is changed by less than this precision,
    // we define an epsilon value of 1 microsecond to use when comparing timestamps.
    private static readonly TimeSpan Epsilon = TimeSpan.FromMicroseconds(1);
    private async Task<Guid> UpdateDialog(
        DialogDto updated, DialogDto? existing, string instanceId, bool isMigration,
        CancellationToken cancellationToken)
    {
        await UpdateActivities(updated, existing, cancellationToken);

        await UpdateTransmissions(updated, existing, instanceId, cancellationToken);

        PruneExistingImmutableEntities(updated, existing);

        var updateResult = await _dialogportenApi.Update(updated, updated.Revision!.Value,
            isSilentUpdate: isMigration,
            cancellationToken: cancellationToken).EnsureSuccess();

        updated.Revision = updateResult.GetEtagHeader();

        return updated.Revision.Value;
    }
    private async Task UpdateTransmissions(DialogDto updated, DialogDto? existing, string instanceId,
        CancellationToken cancellationToken)
    {
        foreach (var updatedTransmission in TransmissionsWithChangedAttachments(updated, existing, instanceId))
        {
            var res = await _dialogportenApi.UpdateTransmission(transmission: updatedTransmission,
                    revision: updated.Revision,
                    dialogId: updated.Id!.Value,
                    transmissionId: updatedTransmission.Id!.Value,
                    cancellationToken: cancellationToken)
                .EnsureSuccess();
            updated.Revision = res.GetEtagHeader();
        }
    }

    /// <summary>
    /// The transmissions in <paramref name="existing"/> whose attachments differ from the ones computed in
    /// <paramref name="updated"/>, given those attachments. We only update transmissions to move PDF receipts into
    /// them, and an update replaces the whole transmission, so everything else stays as Dialogporten has it: the
    /// fields the service owner may have set, the attachments that do not link to the instance's data elements, and
    /// the stored attachment for each data element that stays.
    /// </summary>
    internal static List<TransmissionDto> TransmissionsWithChangedAttachments(
        DialogDto updated, DialogDto? existing, string instanceId)
    {
        if (existing is null) return [];

        var changed = new List<TransmissionDto>();
        foreach (var stored in existing.Transmissions)
        {
            var computed = updated.Transmissions.FirstOrDefault(x => x.Id == stored.Id);
            if (computed is null) continue;

            var computedKeys = computed.Attachments.Select(Key).ToHashSet();
            var adapterOwned = stored.Attachments
                .Where(x => DataElementId(x, instanceId) is not null || computedKeys.Contains(Key(x)))
                .ToList();
            if (adapterOwned.Select(Key).ToHashSet().SetEquals(computedKeys)) continue;

            stored.Attachments = computed.Attachments
                .Select(x => adapterOwned.FirstOrDefault(owned => Key(owned) == Key(x)) ?? x)
                .Concat(stored.Attachments.Except(adapterOwned))
                .ToList();

            // Dialogporten returns the name it looked up for the sender's id, but accepts only one of them.
            if (stored.Sender.ActorId is not null)
            {
                stored.Sender.ActorName = null;
            }

            changed.Add(stored);
        }

        return changed;

        string Key(TransmissionAttachmentDto attachment) =>
            DataElementId(attachment, instanceId) ?? attachment.Id.ToString()!;
    }

    /// <summary>
    /// The id of the instance data element an attachment links to. Its id cannot tell: the adapter has given
    /// transmission attachments ids in more than one way.
    /// </summary>
    private static string? DataElementId(TransmissionAttachmentDto attachment, string instanceId)
    {
        var marker = $"{instanceId}/data/";
        foreach (var url in attachment.Urls)
        {
            if (url.Url is null) continue;
            var unescaped = Uri.UnescapeDataString(url.Url);
            var index = unescaped.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            var candidate = unescaped.AsSpan(index + marker.Length);
            if (candidate.Length >= 36 && Guid.TryParse(candidate[..36], out var id))
            {
                return id.ToString();
            }
        }

        return null;
    }

    private async Task UpdateActivities(DialogDto updated, DialogDto? existing, CancellationToken cancellationToken)
    {
        var activityUpdateRequests = existing?.Activities
            .Join(updated.Activities, x => x.Id, x => x.Id, (prev, next) => (prev, next))
            .Where(x => x.prev.Type == DialogActivityType.FormSaved && (x.next.CreatedAt!.Value - x.prev.CreatedAt!.Value) > Epsilon)
            .Select(x => new { ActivityId = x.next.Id!.Value, NewCreatedAt = x.next.CreatedAt!.Value })
            .ToArray() ?? [];

        foreach (var activityUpdateRequest in activityUpdateRequests)
        {
            var result = await _dialogportenApi.UpdateFormSavedActivityTime(
                    updated.Id!.Value,
                    activityUpdateRequest.ActivityId,
                    updated.Revision!.Value,
                    activityUpdateRequest.NewCreatedAt,
                    cancellationToken: cancellationToken)
                .EnsureSuccess();
            updated.Revision = result.GetEtagHeader();
        }
    }

    private async Task<Guid> RestoreDialog(
        Guid dialogId,
        Guid revision,
        bool disableAltinnEvents,
        CancellationToken cancellationToken)
    {
        var response = await _dialogportenApi
            .Restore(dialogId, revision, disableAltinnEvents, cancellationToken)
            .EnsureSuccess();

        return response.GetEtagHeader();
    }

    private static void PruneExistingImmutableEntities(DialogDto updated, DialogDto? existing)
    {
        if (existing is null) return;

        updated.Transmissions = updated.Transmissions
            .ExceptBy(existing.Transmissions.Select(x => x.Id), x => x.Id)
            .ToList();

        updated.Activities = updated.Activities
            .ExceptBy(existing.Activities.Select(x => x.Id), x => x.Id)
            .ToList();
    }

    private Task UpdateInstanceWithDialogId(
        SyncInstanceCommand dto, Guid dialogId,
        CancellationToken cancellationToken)
    {
        return _storageApi.UpdateDataValues(dto.PartyId, dto.InstanceId, new()
        {
            Values = new()
            {
                { Constants.InstanceDataValueDialogIdKey, dialogId.ToString() }
            }
        }, cancellationToken);
    }

    [LoggerMessage(LogLevel.Warning, "No dialog or instance found for request. {PartyId},{InstanceId},{InstanceCreatedAt},{IsMigration}.")]
    partial void LogNoOpWarning(string partyId, Guid instanceId, DateTimeOffset instanceCreatedAt, bool isMigration);

    [LoggerMessage(LogLevel.Information, "Instance id={Id} is soft-deleted in storage and does not exist in Dialogporten. Creating and deleting immediately afterwards.")]
    partial void LogCreateDialogInSoftDeleteState(string id);

    [LoggerMessage(LogLevel.Warning, "Instance id={Id} has invalid user supplied dialog id. NoOp.")]
    partial void LogInvalidUserSuppliedDialogIdWarning(Guid id);
}
