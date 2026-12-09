using AppBoxCore;
using PixUI.Live;

namespace PixUI.Dynamic;

internal sealed class DataCellProxy : ILivePrimitive
{
    public DataCellProxy(DataRow row, string name)
    {
        _row = row;
        _name = name;
    }

    private readonly DataRow _row;
    private readonly string _name;
    private State? _runtimeState;

    public void CopyFrom(ILiveContext otherCtx, LiveState otherState)
    {
        if (otherState.Value is not ILivePrimitive otherPrimitive)
            throw new NotSupportedException($"{nameof(DataCellProxy)} cannot copy from other: {otherState.Type}");

        var otherRuntimeState = otherPrimitive.GetRuntimeState(otherCtx, otherState);
        _row[_name] = otherState.Type switch
        {
            LiveStateType.String => ((State<string>)otherRuntimeState).Value,
            LiveStateType.Int => otherState.AllowNull
                ? ((State<int?>)otherRuntimeState).Value
                : ((State<int>)otherRuntimeState).Value,
            LiveStateType.Float => otherState.AllowNull
                ? ((State<float?>)otherRuntimeState).Value
                : ((State<float>)otherRuntimeState).Value,
            LiveStateType.Double => otherState.AllowNull
                ? ((State<double?>)otherRuntimeState).Value
                : ((State<double>)otherRuntimeState).Value,
            LiveStateType.DateTime => otherState.AllowNull
                ? ((State<DateTime?>)otherRuntimeState).Value
                : ((State<DateTime>)otherRuntimeState).Value,
            _ => throw new NotImplementedException($"{otherState.Type} is not implemented"),
        };
        //这里暂不通知值更新
    }

    public object? GetDesignValue(ILiveContext ctx)
    {
        return _row.HasValue(_name) ? _row[_name].BoxedValue : null;
    }

    public void NotifyStateChanged()
    {
        _runtimeState?.NotifyValueChanged();
    }

    public State GetRuntimeState(ILiveContext ctx, LiveState state)
    {
        if (_runtimeState != null) return _runtimeState;

        _runtimeState = state.Type switch
        {
            LiveStateType.String => new RxProxy<string>(
                () => _row.HasValue(_name) ? _row[_name].StringValue! : string.Empty,
                v =>
                {
                    _row[_name] = v;
                    _runtimeState?.NotifyValueChanged();
                }),
            LiveStateType.Int => (state.AllowNull
                ? new RxProxy<int?>(
                    () => _row.HasValue(_name) ? _row[_name].NullableIntValue : null,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })
                : new RxProxy<int>(
                    () => _row.HasValue(_name) ? _row[_name].IntValue : 0,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })),
            LiveStateType.Float => (state.AllowNull
                ? new RxProxy<float?>(
                    () => _row.HasValue(_name) ? _row[_name].NullableFloatValue : null,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })
                : new RxProxy<float>(
                    () => _row.HasValue(_name) ? _row[_name].FloatValue : 0,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })),
            LiveStateType.Double => (state.AllowNull
                ? new RxProxy<double?>(
                    () => _row.HasValue(_name) ? _row[_name].NullableDoubleValue : null,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })
                : new RxProxy<double>(
                    () => _row.HasValue(_name) ? _row[_name].DoubleValue : 0,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })),
            LiveStateType.DateTime => (state.AllowNull
                ? new RxProxy<DateTime?>(
                    () => _row.HasValue(_name) ? _row[_name].NullableDateTimeValue : null,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })
                : new RxProxy<DateTime>(
                    () => _row.HasValue(_name) ? _row[_name].DateTimeValue : default,
                    v =>
                    {
                        _row[_name] = v;
                        _runtimeState?.NotifyValueChanged();
                    })),
            //TODO: others
            _ => throw new NotImplementedException()
        };

        return _runtimeState;
    }
}