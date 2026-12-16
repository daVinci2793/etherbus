namespace EtherBus.Core;

public sealed record PersistedServiceState(
    IReadOnlyList<SavedFavorite> Favorites,
    ServiceConfig? Config = null);

public static class ServiceConfigurationValidation
{
    public static Result<bool> Validate(PersistedServiceState state)
    {
        if (state.Favorites is null)
        {
            return Result<bool>.Fail("INVALID_STATE", "The favorites collection is missing.");
        }

        foreach (var favorite in state.Favorites)
        {
            if (favorite is null || !Enum.IsDefined(favorite.Policy))
            {
                return Result<bool>.Fail("INVALID_STATE", "A saved favorite has an invalid policy.");
            }

            var host = DeviceLifecycleEngine.ValidateHostAddress(favorite.ServerIp);
            if (!host.IsSuccess)
            {
                return Result<bool>.Fail(host.ErrorCode, host.ErrorMessage);
            }

            var bus = DeviceLifecycleEngine.ValidateBusId(favorite.BusId);
            if (!bus.IsSuccess)
            {
                return Result<bool>.Fail(bus.ErrorCode, bus.ErrorMessage);
            }

            if (favorite.HardwareId is null)
            {
                return Result<bool>.Fail("INVALID_HARDWARE_ID", "Hardware ID must not be null.");
            }

            if (favorite.HardwareId.Length > 0)
            {
                var hardwareId = DeviceLifecycleEngine.ValidateHardwareId(favorite.HardwareId);
                if (!hardwareId.IsSuccess)
                {
                    return Result<bool>.Fail(hardwareId.ErrorCode, hardwareId.ErrorMessage);
                }
            }
        }
        if (state.Config is null)
        {
            return Result<bool>.Ok(true);
        }

        if (!string.IsNullOrWhiteSpace(state.Config.DefaultHostIp))
        {
            var host = DeviceLifecycleEngine.ValidateHostAddress(state.Config.DefaultHostIp);
            if (!host.IsSuccess)
            {
                return Result<bool>.Fail(host.ErrorCode, host.ErrorMessage);
            }
        }
        if (state.Config.SunshinePort is < 1024 or > 65535)
        {
            return Result<bool>.Fail("INVALID_PORT", "Sunshine port must be between 1024 and 65535.");
        }

        var slots = GamepadSlotRouter.ValidateSlotSet(state.Config.GamepadSlots ?? []);
        return slots.IsSuccess ? Result<bool>.Ok(true) : Result<bool>.Fail(slots.ErrorCode, slots.ErrorMessage);
    }
}
