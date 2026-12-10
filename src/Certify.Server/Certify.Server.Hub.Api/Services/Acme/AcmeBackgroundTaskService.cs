using Certify.Client;
using Certify.Models;
using Certify.Server.Hub.Api.Models.Acme;
using Certify.Server.Hub.Api.Services;
using Certify.Server.Hub.Api.SignalR.ManagementHub;

namespace Certify.Server.Hub.Api.Services.Acme
{
    /// <summary>
    /// Background service for processing ACME order tasks and sweeping stale orders.
    ///
    /// ACME clients are not hub principals, so the hub makes (and records) every change to an order's temporary
    /// managed certificate as the system principal.
    /// </summary>
    public class AcmeBackgroundTaskService : BackgroundService
    {
        /// <summary>
        /// Orders unchanged for this long, with no task queued or running, are eligible for automatic cleanup.
        /// </summary>
        public static readonly TimeSpan OrderMaxAge = TimeSpan.FromMinutes(10);

        private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(30);

        private static readonly TimeSpan QueueRestartDelay = TimeSpan.FromSeconds(5);

        private readonly ILogger<AcmeBackgroundTaskService> _logger;
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly AcmeOrderTaskQueue _taskQueue;

        public AcmeBackgroundTaskService(ILogger<AcmeBackgroundTaskService> logger, IServiceScopeFactory serviceScopeFactory)
        {
            _logger = logger;
            _serviceScopeFactory = serviceScopeFactory;
            _taskQueue = new AcmeOrderTaskQueue(logger);
        }

        /// <summary>
        /// Enqueue a new ACME order task for background processing
        /// </summary>
        public Task<bool> EnqueueOrderProcessingTask(string orderId, string managedCertificateId, string hubInstanceId)
        {
            var task = new AcmeOrderTask
            {
                Type = AcmeTaskType.ProcessOrder,
                OrderId = orderId,
                ManagedCertificateId = managedCertificateId,
                HubInstanceId = hubInstanceId,
                CreatedAt = DateTime.UtcNow
            };

            return Task.FromResult(_taskQueue.TryEnqueue(task));
        }

        /// <summary>
        /// Enqueue a new ACME order finalization task for background processing
        /// </summary>
        public Task<bool> EnqueueOrderFinalizationTask(string orderId, string csr, string baseUrl, string hubInstanceId)
        {
            var task = new AcmeOrderTask
            {
                Type = AcmeTaskType.FinalizeOrder,
                OrderId = orderId,
                Csr = csr,
                BaseUrl = baseUrl,
                HubInstanceId = hubInstanceId,
                CreatedAt = DateTime.UtcNow
            };

            return Task.FromResult(_taskQueue.TryEnqueue(task));
        }

        /// <summary>
        /// Removes an ACME order, its authorizations, and any associated temporary managed certificate.
        /// </summary>
        public static async Task CleanupOrderAsync(
            AcmeServerConfig configService,
            ManagementAPI mgmtApi,
            AcmeOrder order,
            ILogger logger,
            string? hubInstanceIdFallback = null)
        {
            if (order == null || string.IsNullOrWhiteSpace(order.Id))
            {
                return;
            }

            var hubInstanceId = !string.IsNullOrWhiteSpace(order.HubInstanceId)
                ? order.HubInstanceId
                : hubInstanceIdFallback;

            if (!string.IsNullOrWhiteSpace(order.ManagedCertificateId) && !string.IsNullOrWhiteSpace(hubInstanceId))
            {
                try
                {
                    var result = await mgmtApi.RemoveManagedCertificate(hubInstanceId, order.ManagedCertificateId, PrincipalAccess.SystemAuthContext);
                    if (!result.IsSuccess)
                    {
                        logger.LogWarning("Failed to remove temporary managed certificate {ManagedCertificateId} for ACME order {OrderId}: {Message}", order.ManagedCertificateId, order.Id, result.Message);

                        // Keep retrying briefly for transient instance errors, but drop orders well past expiry
                        // (e.g. item already deleted or instance permanently removed) so they do not retry forever.
                        if (order.Expires > DateTime.UtcNow.AddHours(-1))
                        {
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to remove temporary managed certificate {ManagedCertificateId} for ACME order {OrderId}", order.ManagedCertificateId, order.Id);
                    if (order.Expires > DateTime.UtcNow.AddHours(-1))
                    {
                        return;
                    }
                }
            }

            await configService.RemoveAcmeOrder(order.Id);
            logger.LogInformation("Cleaned up ACME order {OrderId}", order.Id);
        }

        /// <summary>
        /// Executes queue processing and periodic stale-order cleanup until cancelled.
        /// </summary>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("ACME Background Task Service is starting");

            var queueTask = RunQueueAsync(stoppingToken);
            var cleanupTask = RunCleanupLoopAsync(stoppingToken);

            await Task.WhenAll(queueTask, cleanupTask);
        }

        /// <summary>
        /// Runs the order task queue until it is closed or the service stops. Nothing else restarts a background
        /// service, so a queue which stops on an error is logged and started again rather than left with orders
        /// which are accepted but never processed.
        /// </summary>
        private async Task RunQueueAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await _taskQueue.RunAsync(ProcessTask, stoppingToken);
                    return;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "ACME order task queue stopped unexpectedly, restarting in {delay}s", QueueRestartDelay.TotalSeconds);
                }

                try
                {
                    await Task.Delay(QueueRestartDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task RunCleanupLoopAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(CleanupInterval);

            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    await RunCleanupPassAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // expected on shutdown
            }
        }

        /// <summary>
        /// One cleanup pass. A failure is logged and left for the next pass, only cancellation is thrown.
        /// </summary>
        internal async Task RunCleanupPassAsync(CancellationToken stoppingToken)
        {
            try
            {
                await CleanupStaleOrdersAsync(stoppingToken);
                await CleanupOrphanedManagedOrderItemsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error during ACME background cleanup pass");
            }
        }

        private async Task CleanupStaleOrdersAsync(CancellationToken cancellationToken)
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var configService = scope.ServiceProvider.GetRequiredService<AcmeServerConfig>();
            var mgmtApi = scope.ServiceProvider.GetRequiredService<ManagementAPI>();
            var stateProvider = scope.ServiceProvider.GetService<IInstanceManagementStateProvider>();

            var hubInstanceIdFallback = stateProvider?.GetManagementHubInstanceId();
            // an order with a task queued or running is still in progress, however long that takes
            var staleOrders = configService.GetStaleAcmeOrders()
                .Where(o => !_taskQueue.HasPendingTasks(o.Id))
                .ToList();

            if (staleOrders.Count == 0)
            {
                return;
            }

            _logger.LogInformation("Cleaning up {Count} stale ACME order(s) unchanged for {MaxAge}", staleOrders.Count, OrderMaxAge);

            foreach (var order in staleOrders)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await CleanupOrderAsync(configService, mgmtApi, order, _logger, hubInstanceIdFallback);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed stale cleanup for ACME order {OrderId}", order.Id);
                }
            }
        }

        /// <summary>
        /// Removes temporary managed items created for hub Managed ACME orders where the originating order state
        /// is no longer tracked (e.g. the in-memory order cache was discarded by a service restart).
        /// </summary>
        private async Task CleanupOrphanedManagedOrderItemsAsync(CancellationToken cancellationToken)
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var configService = scope.ServiceProvider.GetRequiredService<AcmeServerConfig>();
            var mgmtApi = scope.ServiceProvider.GetRequiredService<ManagementAPI>();

            var knownOrderIds = new HashSet<string>(
                configService.GetAcmeOrders()
                    .Select(o => o.Id)
                    .Where(id => !string.IsNullOrWhiteSpace(id))!,
                StringComparer.OrdinalIgnoreCase);

            var cutoff = DateTimeOffset.UtcNow - OrderMaxAge;

            foreach (var instanceItems in mgmtApi.GetManagedInstanceItems().Values)
            {
                if (string.IsNullOrWhiteSpace(instanceItems.InstanceId))
                {
                    continue;
                }

                foreach (var item in instanceItems.Items ?? [])
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    var orderInfo = item.ManagedAcmeOrder;

                    if (orderInfo == null || string.IsNullOrWhiteSpace(item.Id))
                    {
                        continue;
                    }

                    // still within the normal order lifetime, leave it to complete
                    if (orderInfo.DateCreated == default || orderInfo.DateCreated > cutoff)
                    {
                        continue;
                    }

                    // order state is still tracked, the stale order sweep owns cleanup for this item
                    if (!string.IsNullOrWhiteSpace(orderInfo.OrderId) && knownOrderIds.Contains(orderInfo.OrderId))
                    {
                        continue;
                    }

                    try
                    {
                        var result = await mgmtApi.RemoveManagedCertificate(instanceItems.InstanceId, item.Id, PrincipalAccess.SystemAuthContext);

                        if (result.IsSuccess)
                        {
                            _logger.LogInformation("Removed orphaned Managed ACME order item {ManagedCertificateId} (order {OrderId})", item.Id, orderInfo.OrderId);
                        }
                        else
                        {
                            _logger.LogWarning("Failed to remove orphaned Managed ACME order item {ManagedCertificateId} (order {OrderId}): {Message}", item.Id, orderInfo.OrderId, result.Message);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed orphan cleanup for Managed ACME order item {ManagedCertificateId}", item.Id);
                    }
                }
            }
        }

        private async Task ProcessTask(AcmeOrderTask task, CancellationToken cancellationToken)
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var configService = scope.ServiceProvider.GetRequiredService<AcmeServerConfig>();
            var mgmtApi = scope.ServiceProvider.GetRequiredService<ManagementAPI>();

            switch (task.Type)
            {
                case AcmeTaskType.ProcessOrder:
                    await ProcessOrderTask(task, configService, mgmtApi, cancellationToken);
                    break;
                case AcmeTaskType.FinalizeOrder:
                    await ProcessFinalizationTask(task, configService, mgmtApi, cancellationToken);
                    break;
            }
        }

        private async Task ProcessOrderTask(AcmeOrderTask task, AcmeServerConfig configService, ManagementAPI mgmtApi, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Processing ACME order {OrderId}", task.OrderId);

            try
            {
                await mgmtApi.PerformManagedCertificateRequestAndWait(task.HubInstanceId, task.ManagedCertificateId, PrincipalAccess.SystemAuthContext, cancellationToken);

                var itemStatus = await mgmtApi.GetManagedCertificate(task.HubInstanceId, task.ManagedCertificateId, PrincipalAccess.SystemAuthContext);
                var orderDetails = await configService.GetAcmeOrder(task.OrderId);

                if (orderDetails == null)
                {
                    _logger.LogWarning("ACME order {OrderId} no longer exists after processing", task.OrderId);
                    return;
                }

                // Ensure cleanup metadata is retained even if the order was stored before these fields existed.
                orderDetails.ManagedCertificateId ??= task.ManagedCertificateId;
                orderDetails.HubInstanceId ??= task.HubInstanceId;

                if (itemStatus?.LastRenewalStatus == RequestState.Paused)
                {
                    orderDetails.Status = OrderStatus.ReadyForInternalFinalization;
                    await configService.StoreAcmeOrder(task.OrderId, orderDetails);
                    _logger.LogInformation("ACME order {OrderId} is ready for finalization", task.OrderId);
                    return;
                }

                _logger.LogWarning("ACME order {OrderId} failed during processing", task.OrderId);
                await CleanupOrderAsync(configService, mgmtApi, orderDetails, _logger, task.HubInstanceId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process ACME order {OrderId}", task.OrderId);

                var orderDetails = await configService.GetAcmeOrder(task.OrderId);
                if (orderDetails != null)
                {
                    orderDetails.ManagedCertificateId ??= task.ManagedCertificateId;
                    orderDetails.HubInstanceId ??= task.HubInstanceId;
                    await CleanupOrderAsync(configService, mgmtApi, orderDetails, _logger, task.HubInstanceId);
                }
                else if (!string.IsNullOrWhiteSpace(task.ManagedCertificateId))
                {
                    try
                    {
                        await mgmtApi.RemoveManagedCertificate(task.HubInstanceId, task.ManagedCertificateId, PrincipalAccess.SystemAuthContext);
                    }
                    catch (Exception cleanupEx)
                    {
                        _logger.LogWarning(cleanupEx, "Failed to remove temporary managed certificate {ManagedCertificateId} after missing order {OrderId}", task.ManagedCertificateId, task.OrderId);
                    }
                }
            }
        }

        private async Task ProcessFinalizationTask(AcmeOrderTask task, AcmeServerConfig configService, ManagementAPI mgmtApi, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Processing ACME order finalization {OrderId}", task.OrderId);

            AcmeOrder? updatedOrder = null;

            try
            {
                // the queue runs this after the order's processing task, so a failed order has already been removed
                updatedOrder = await configService.GetAcmeOrder(task.OrderId);
                if (updatedOrder == null)
                {
                    _logger.LogError("Order {OrderId} not found for finalization", task.OrderId);
                    return;
                }

                updatedOrder.HubInstanceId ??= task.HubInstanceId;

                if (updatedOrder.Status != OrderStatus.ReadyForInternalFinalization)
                {
                    _logger.LogError("Order {OrderId} was not ready for finalization once processed", task.OrderId);
                    await CleanupOrderAsync(configService, mgmtApi, updatedOrder, _logger, task.HubInstanceId);
                    return;
                }

                updatedOrder.Status = OrderStatus.InternalFinalizationInProgress;
                await configService.StoreAcmeOrder(task.OrderId, updatedOrder);

                var managedCertId = !string.IsNullOrWhiteSpace(updatedOrder.ManagedCertificateId)
                    ? updatedOrder.ManagedCertificateId
                    : task.ManagedCertificateId;

                if (string.IsNullOrWhiteSpace(managedCertId))
                {
                    _logger.LogError("Order {OrderId} has no managed certificate id for finalization", task.OrderId);
                    await CleanupOrderAsync(configService, mgmtApi, updatedOrder, _logger, task.HubInstanceId);
                    return;
                }

                var hubInstanceId = !string.IsNullOrWhiteSpace(updatedOrder.HubInstanceId)
                    ? updatedOrder.HubInstanceId
                    : task.HubInstanceId;

                var managedCert = await mgmtApi.GetManagedCertificate(hubInstanceId, managedCertId, PrincipalAccess.SystemAuthContext);
                if (managedCert == null)
                {
                    _logger.LogError("Managed certificate {ManagedCertificateId} not found for order {OrderId}", managedCertId, task.OrderId);
                    await CleanupOrderAsync(configService, mgmtApi, updatedOrder, _logger, hubInstanceId);
                    return;
                }

                managedCert.RequestConfig.CustomCSR = FormatCsrPem(task.Csr);
                await mgmtApi.UpdateManagedCertificate(hubInstanceId, managedCert, PrincipalAccess.SystemAuthContext);

                await mgmtApi.PerformManagedCertificateRequestAndWait(hubInstanceId, managedCertId, PrincipalAccess.SystemAuthContext, cancellationToken);

                managedCert = await mgmtApi.GetManagedCertificate(hubInstanceId, managedCertId, PrincipalAccess.SystemAuthContext);

                if (managedCert?.LastRenewalStatus == RequestState.Success)
                {
                    var certId = Guid.NewGuid().ToString("N");
                    updatedOrder.Certificate = $"{task.BaseUrl}/cert/{certId}";
                    updatedOrder.Status = OrderStatus.Valid;
                    updatedOrder.ManagedCertificateId = managedCertId;
                    updatedOrder.HubInstanceId = hubInstanceId;

                    await configService.StoreAcmeOrder(task.OrderId, updatedOrder);

                    _logger.LogInformation("ACME order {OrderId} finalization completed successfully", task.OrderId);
                }
                else
                {
                    _logger.LogWarning("ACME order {OrderId} finalization failed.", task.OrderId);
                    updatedOrder.ManagedCertificateId = managedCertId;
                    updatedOrder.HubInstanceId = hubInstanceId;
                    await CleanupOrderAsync(configService, mgmtApi, updatedOrder, _logger, hubInstanceId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to finalize ACME order {OrderId}", task.OrderId);

                updatedOrder ??= await configService.GetAcmeOrder(task.OrderId);
                if (updatedOrder != null)
                {
                    updatedOrder.ManagedCertificateId ??= task.ManagedCertificateId;
                    updatedOrder.HubInstanceId ??= task.HubInstanceId;
                    await CleanupOrderAsync(configService, mgmtApi, updatedOrder, _logger, task.HubInstanceId);
                }
                else if (!string.IsNullOrWhiteSpace(task.ManagedCertificateId))
                {
                    try
                    {
                        await mgmtApi.RemoveManagedCertificate(task.HubInstanceId, task.ManagedCertificateId, PrincipalAccess.SystemAuthContext);
                    }
                    catch (Exception cleanupEx)
                    {
                        _logger.LogWarning(cleanupEx, "Failed to remove temporary managed certificate {ManagedCertificateId} after finalization error for order {OrderId}", task.ManagedCertificateId, task.OrderId);
                    }
                }
            }
        }

        private static string FormatCsrPem(string csr)
        {
            return $"-----BEGIN CERTIFICATE REQUEST-----\n{Convert.ToBase64String(Certify.Management.Util.FromUrlSafeBase64String(csr), Base64FormattingOptions.InsertLineBreaks)}\n-----END CERTIFICATE REQUEST-----";
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("ACME Background Task Service is stopping");
            _taskQueue.Complete();
            await base.StopAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Represents a task to be processed by the ACME background service
    /// </summary>
    public class AcmeOrderTask
    {
        /// <summary>
        /// Gets or sets the type of ACME task to be processed.
        /// </summary>
        public AcmeTaskType Type { get; set; }
        /// <summary>
        /// Gets or sets the unique identifier for the ACME order.
        /// </summary>
        public string OrderId { get; set; } = string.Empty;
        public string ManagedCertificateId { get; set; } = string.Empty;
        public string Csr { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;
        public string HubInstanceId { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>
    /// Specifies the type of ACME task to be processed by the background service.
    /// </summary>
    public enum AcmeTaskType
    {
        ProcessOrder,
        FinalizeOrder
    }
}
