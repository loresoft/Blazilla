using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;

using Blazilla.ValidatorSelectors;

using FluentValidation;
using FluentValidation.Internal;
using FluentValidation.Results;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;

namespace Blazilla;

/// <summary>
/// A component that integrates FluentValidation with form <see cref="Microsoft.AspNetCore.Components.Forms.EditContext"/>
/// validation system. This component provides real-time validation feedback and integrates with EditContext
/// to display validation messages in forms.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="FluentValidator"/> component must be placed inside an EditForm
/// and requires a cascading EditContext parameter. It can automatically resolve validators
/// from the dependency injection container or accept a validator directly via the
/// <see cref="Validator"/> parameter.
/// </para>
/// <para>
/// The component supports field-level validation on change, form-level validation on submit,
/// and rule set filtering. Field-level validation always runs through FluentValidation's asynchronous
/// pipeline, which supports both synchronous and asynchronous rules (MustAsync, etc.). Form-level validation
/// runs asynchronously when requested through <c>ValidateAsync</c>; otherwise, it runs synchronously. Use
/// <see cref="EditContextExtensions.ValidateAsync(Microsoft.AspNetCore.Components.Forms.EditContext, IEnumerable{string}, CancellationToken)"/>
/// to validate the form and wait for all asynchronous rules to complete.
/// </para>
/// <para>
/// On .NET 11 and later, validation work is registered with the native asynchronous validation support
/// of <see cref="Microsoft.AspNetCore.Components.Forms.EditContext"/>, so pending field validations are
/// canceled when superseded and <c>EditForm</c> awaits validation before invoking submit callbacks.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// &lt;EditForm Model="@model"&gt;
///     &lt;FluentValidator /&gt;
///     &lt;ValidationSummary /&gt;
///
///     &lt;InputText @bind-Value="model.Name" /&gt;
///     &lt;ValidationMessage For="@(() =&gt; model.Name)" /&gt;
/// &lt;/EditForm&gt;
/// </code>
/// </example>
/// <seealso cref="Microsoft.AspNetCore.Components.Forms.EditContext"/>
/// <seealso cref="IValidator"/>
public class FluentValidator : ComponentBase, IDisposable
{
    /// <summary>
    /// The key used to store the pending validation task in the EditContext properties.
    /// </summary>
    /// <remarks>
    /// Only used on frameworks earlier than .NET 11. On .NET 11 and later, pending validation work is tracked
    /// by the <see cref="Microsoft.AspNetCore.Components.Forms.EditContext"/> itself.
    /// </remarks>
    public const string PendingTask = "__FluentValidation_Task";

    /// <summary>
    /// The key used to store the rule sets to apply in the EditContext properties.
    /// </summary>
    public const string RuleSetProperty = "__FluentValidation_RuleSet";

    /// <summary>
    /// The key used to indicate in the EditContext properties that validation was requested asynchronously.
    /// </summary>
    /// <remarks>
    /// Only used on frameworks earlier than .NET 11. Set by ValidateAsync so form-level validation runs asynchronously.
    /// </remarks>
    public const string AsyncRequestProperty = "__FluentValidation_AsyncRequest";


    private static readonly ConcurrentDictionary<Type, Type> _validatorTypeCache = new();
    private static readonly ConcurrentDictionary<Type, Type> _validationContextTypeCache = new();

    private readonly PathResolver _pathResolver = new();

    private EditContext? _currentContext;
    private ValidationMessageStore? _messages;
    private IValidator? _currentValidator;
    private Type _modelType = null!;

    /// <summary>
    /// Gets or sets the service provider used to resolve validators from the dependency injection container.
    /// This property is automatically injected by the Blazor framework.
    /// </summary>
    [Inject]
    protected IServiceProvider ServiceProvider { get; set; } = default!;

    /// <summary>
    /// Gets or sets the logger used for logging validation events.
    /// This property is automatically injected by the Blazor framework.
    /// </summary>
    [Inject]
    protected ILogger<FluentValidator> Logger { get; set; } = default!;

    /// <summary>
    /// Gets or sets the EditContext that provides the validation context for the form.
    /// This parameter is automatically provided by the parent EditForm component.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown during initialization if no EditContext is available.
    /// </exception>
    [CascadingParameter]
    protected EditContext? EditContext { get; set; }

    /// <summary>
    /// Gets or sets the FluentValidation validator to use for validation.
    /// If not specified, the component will attempt to resolve a validator
    /// from the service provider based on the model type.
    /// </summary>
    /// <remarks>
    /// When provided, this validator takes precedence over any validator
    /// that might be registered in the dependency injection container.
    /// </remarks>
    [Parameter]
    public IValidator? Validator { get; set; }

    /// <summary>
    /// Gets or sets the collection of rule sets to execute during validation.
    /// Only validation rules that belong to the specified rule sets will be executed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rule sets allow you to group validation rules and execute only specific
    /// groups of rules in different scenarios. This is useful when you have
    /// different validation requirements for create vs. update operations.
    /// </para>
    /// <para>
    /// If both <see cref="RuleSets"/> and <see cref="AllRules"/> are specified,
    /// <see cref="AllRules"/> takes precedence.
    /// </para>
    /// </remarks>
    [Parameter]
    public IEnumerable<string>? RuleSets { get; set; }

    /// <summary>
    /// Gets or sets a custom validator selector that determines which validation rules to execute.
    /// This provides fine-grained control over rule selection beyond simple rule sets.
    /// </summary>
    /// <remarks>
    /// When specified, this selector has the highest priority and will be combined
    /// with other selectors (field-specific and rule set selectors) using a composite selector.
    /// </remarks>
    [Parameter]
    public IValidatorSelector? Selector { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to execute all validation rules,
    /// including those in rule sets, during validation. Default is <c>false</c>.
    /// </summary>
    /// <remarks>
    /// When set to <c>true</c>, this parameter overrides any <see cref="RuleSets"/>
    /// specification and causes all rules to be executed regardless of their rule set membership.
    /// </remarks>
    [Parameter]
    public bool AllRules { get; set; }


    /// <summary>
    /// Gets or sets a value indicating whether to use asynchronous validation mode. This property is obsolete and ignored.
    /// </summary>
    /// <remarks>
    /// Form-level validation runs asynchronously when requested through
    /// <see cref="EditContextExtensions.ValidateAsync(Microsoft.AspNetCore.Components.Forms.EditContext, IEnumerable{string}, CancellationToken)"/>
    /// and synchronously when requested through <c>EditContext.Validate()</c>. Field-level validation always runs
    /// asynchronously. Remove this parameter.
    /// </remarks>
    [Parameter]
    [Obsolete("AsyncMode is ignored and can be removed. Form validation runs asynchronously when requested through EditContext.ValidateAsync().")]
    public bool AsyncMode { get; set; }


    /// <summary>
    /// Initializes the component by setting up the validation context and subscribing to validation events.
    /// This method is called once when the component is first rendered.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no EditContext is available or when no suitable validator can be found for the model type.
    /// </exception>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The dynamic DI lookup is optional. AOT callers can pass Validator directly to avoid runtime generic service resolution.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The dynamic DI lookup is optional. AOT callers can pass Validator directly, and PathResolver documents the public-property preservation requirement for nested field paths.")]
    protected override void OnInitialized()
    {
        if (EditContext == null)
        {
            throw new InvalidOperationException(
                $"{nameof(FluentValidator)} requires a cascading parameter of type {nameof(EditContext)}.");
        }

        _currentContext = EditContext;
        _messages = new ValidationMessageStore(_currentContext);

        _modelType = _currentContext.Model.GetType();

        _currentContext.OnFieldChanged += OnFieldChanged;
        _currentContext.OnValidationRequested += OnValidationRequested;

        _currentValidator = Validator;
        if (_currentValidator == null)
            _currentValidator = ResolveValidator(ServiceProvider, _modelType);

        if (_currentValidator == null)
        {
            Logger.LogWarning(
                "No validator found for model type {ModelType}. To use FluentValidator, register a validator for this model type or pass one directly to the Validator parameter.",
                _modelType.FullName
            );
        }
    }

    /// <summary>
    /// Validates that the EditContext parameter has not changed between renders.
    /// This component does not support dynamic EditContext changes.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the EditContext parameter changes after the component has been initialized.
    /// </exception>
    protected override void OnParametersSet()
    {
        // EditContext change is not supported
        if (EditContext == _currentContext)
            return;

        throw new InvalidOperationException(
            $"{GetType()} does not support changing the {nameof(EditContext)} dynamically.");
    }


    /// <summary>
    /// Handles field changed events from the EditContext and performs validation for the changed field.
    /// This method is called whenever a form field value changes.
    /// </summary>
    /// <param name="sender">The source of the event.</param>
    /// <param name="eventArgs">The event arguments containing the field identifier.</param>
    /// <remarks>
    /// On .NET 11 and later, the field validation is registered with the EditContext, which cancels any
    /// previous pending validation for the same field. On earlier frameworks, the validation is awaited directly.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "PathResolver.FindPath documents the public-property preservation requirement for nested field paths in trimmed apps.")]
#if NET11_0_OR_GREATER
    private void OnFieldChanged(object? sender, FieldChangedEventArgs eventArgs)
#else
    private async void OnFieldChanged(object? sender, FieldChangedEventArgs eventArgs)
#endif
    {
        if (_currentContext == null || _currentValidator == null)
            return;

        var fieldIdentifier = eventArgs.FieldIdentifier;

        // if the field belongs to a different model, we need to find the correct path
        var fieldName = ReferenceEquals(fieldIdentifier.Model, _currentContext.Model)
            ? fieldIdentifier.FieldName
            : _pathResolver.FindPath(_currentContext.Model, fieldIdentifier);

        // fallback to original field name if path resolution fails
        fieldName ??= fieldIdentifier.FieldName;

        // build context for the specific field
        var validationContext = BuildContext(fieldName);
        if (validationContext == null)
            return;

#if NET11_0_OR_GREATER
        _currentContext.RegisterAsyncFieldValidator(fieldIdentifier, token => ValidateFormAsync(validationContext, fieldIdentifier, token));
#else
        await ValidateFormAsync(validationContext, fieldIdentifier, CancellationToken.None);
#endif
    }

    /// <summary>
    /// Handles validation requested events from the EditContext and performs full model validation.
    /// This method is called when the entire form is validated, typically on form submission.
    /// </summary>
    /// <param name="sender">The source of the event.</param>
    /// <param name="eventArgs">The event arguments for the validation request.</param>
    /// <remarks>
    /// <para>
    /// When validation is requested synchronously through <c>EditContext.Validate</c>, the model is validated synchronously.
    /// </para>
    /// <para>
    /// Otherwise, on .NET 11 and later, the model validation is registered as an asynchronous validator on the
    /// <paramref name="eventArgs"/> so it is awaited by <c>EditContext.ValidateAsync</c>. On earlier frameworks,
    /// the validation task is stored in the EditContext properties under <see cref="PendingTask"/> so it can be
    /// awaited by <see cref="EditContextExtensions"/>.
    /// </para>
    /// </remarks>
#if NET11_0_OR_GREATER
    private void OnValidationRequested(object? sender, ValidationRequestedEventArgs eventArgs)
#else
    private async void OnValidationRequested(object? sender, ValidationRequestedEventArgs eventArgs)
#endif
    {
        if (_currentContext == null || _currentValidator == null)
            return;

        // build context for the entire model
        var context = BuildContext();
        if (context == null)
            return;

        var asyncMode = GetAsyncMode(eventArgs);
        if (!asyncMode)
        {
            ValidateForm(context, fieldIdentifier: null);
            return;
        }

#if NET11_0_OR_GREATER
        eventArgs.AddAsyncValidator(token => ValidateFormAsync(context, fieldIdentifier: null, token));
#else
        var task = ValidateFormAsync(context, fieldIdentifier: null, CancellationToken.None);

        // store pending task in EditContext properties so it can be awaited if needed
        // used in EditContextExtensions.ValidateAsync() to prevent premature form submission
        _currentContext.Properties[PendingTask] = task;

        // await the task so message store is updated when task completes
        await task.ConfigureAwait(false);
#endif
    }



    /// <summary>
    /// Runs the validator asynchronously and applies the results to the validation message store.
    /// </summary>
    /// <param name="validationContext">The validation context to validate.</param>
    /// <param name="fieldIdentifier">
    /// The field being validated, or <see langword="null"/> to validate the entire model.
    /// When specified, existing messages for the field are cleared before validation starts.
    /// </param>
    /// <param name="cancellationToken">A token that cancels validation when it is superseded or no longer needed.</param>
    /// <returns>A <see cref="Task"/> that completes when validation results have been applied.</returns>
    /// <remarks>
    /// If validation is canceled, no results are applied.
    /// </remarks>
    private async Task ValidateFormAsync(
        IValidationContext validationContext,
        FieldIdentifier? fieldIdentifier = default,
        CancellationToken cancellationToken = default)
    {
        if (_currentContext == null || _currentValidator == null)
            return;

        // Clear stale messages so the field shows neutral state
        if (fieldIdentifier.HasValue)
            _messages?.Clear(fieldIdentifier.Value);

        ValidationResult? result;

        try
        {
            result = await _currentValidator.ValidateAsync(validationContext, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled (field re-edited or form submitting); the superseding RegisterAsyncFieldValidator
            // call already notified with the cleared messages.
            return;
        }

        ApplyValidationResults(result, fieldIdentifier);

        _currentContext.NotifyValidationStateChanged();
    }

    /// <summary>
    /// Runs the validator synchronously and applies the results to the validation message store.
    /// </summary>
    /// <param name="validationContext">The validation context to validate.</param>
    /// <param name="fieldIdentifier">
    /// The field being validated, or <see langword="null"/> to validate the entire model.
    /// When specified, existing messages for the field are cleared before validation starts.
    /// </param>
    /// <remarks>
    /// If validation is canceled, no results are applied.
    /// </remarks>
    private void ValidateForm(
        IValidationContext validationContext,
        FieldIdentifier? fieldIdentifier = default)
    {
        if (_currentContext == null || _currentValidator == null)
            return;

        // Clear stale messages so the field shows neutral state
        if (fieldIdentifier.HasValue)
            _messages?.Clear(fieldIdentifier.Value);

        ValidationResult? result;

        try
        {
            result = _currentValidator.Validate(validationContext);
        }
        catch (OperationCanceledException)
        {
            // Cancelled (field re-edited or form submitting); the superseding RegisterAsyncFieldValidator
            // call already notified with the cleared messages.
            return;
        }

        ApplyValidationResults(result, fieldIdentifier);

        _currentContext.NotifyValidationStateChanged();
    }


    /// <summary>
    /// Builds a validation context for the specified field or the entire model.
    /// </summary>
    /// <param name="fieldName">The name of the specific field to validate, or null to validate the entire model.</param>
    /// <returns>A validation context configured with the appropriate validator selector, or null if the context cannot be created.</returns>
    /// <exception cref="InvalidOperationException">Thrown when no current EditContext is available.</exception>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "ValidationContext<T> is created without expression compilation. The runtime model type is provided by the application and must be preserved for AOT.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "ValidationContext<T> construction is limited to the runtime model type supplied by the application.")]
    private IValidationContext? BuildContext(string? fieldName = null)
    {
        if (_currentContext == null)
            return null;

        var selector = CreateSelector(fieldName);

        return CreateValidationContext(_currentContext.Model, propertyChain: null, selector);
    }

    /// <summary>
    /// Creates a validator selector based on the component's configuration and the specified field name.
    /// The selector determines which validation rules will be executed.
    /// </summary>
    /// <param name="fieldName">The name of the specific field to create a selector for, or null for full model validation.</param>
    /// <returns>A validator selector that determines which validation rules to execute.</returns>
    /// <remarks>
    /// The selector prioritizes sources in the following order:
    /// 1. Custom <see cref="Selector"/> (highest priority)
    /// 2. Rule set selector based on <see cref="AllRules"/> or <see cref="RuleSets"/> (lowest priority)
    /// A field-specific selector is combined with the chosen selector to constrain the rules when <paramref name="fieldName"/> is specified.
    /// </remarks>
    private IValidatorSelector CreateSelector(string? fieldName)
    {
        object? ruleSetProperty = null;
        EditContext?.Properties.TryGetValue(RuleSetProperty, out ruleSetProperty);

        // if nothing is specified, use the default selector
        if (Selector == null && fieldName == null && !AllRules && !HasAnyRuleSets(ruleSetProperty))
            return ValidatorOptions.Global.ValidatorSelectors.DefaultValidatorSelectorFactory();

        var selectors = new List<IValidatorSelector>();

        // custom selector always has highest priority
        if (Selector != null)
            selectors.Add(Selector);

        // rule-set selector has lowest priority
        if (ruleSetProperty is IEnumerable<string> ruleSets)
        {
            var paramSelector = ValidatorOptions.Global.ValidatorSelectors.RulesetValidatorSelectorFactory(ruleSets);
            selectors.Add(paramSelector);
        }
        else if (AllRules)
        {
            var allSelector = ValidatorOptions.Global.ValidatorSelectors.RulesetValidatorSelectorFactory([RulesetValidatorSelector.WildcardRuleSetName]);
            selectors.Add(allSelector);
        }
        else if (RuleSets?.Any() == true)
        {
            var rulesetSelector = ValidatorOptions.Global.ValidatorSelectors.RulesetValidatorSelectorFactory(RuleSets);
            selectors.Add(rulesetSelector);
        }

        var primarySelector = default(IValidatorSelector);

        // if no selectors, use default
        if (selectors.Count == 0)
            primarySelector = ValidatorOptions.Global.ValidatorSelectors.DefaultValidatorSelectorFactory();

        // if only one selector, use it directly
        else if (selectors.Count == 1)
            primarySelector = selectors[0];

        // combine all selectors into one
        else
            primarySelector = ValidatorOptions.Global.ValidatorSelectors.CompositeValidatorSelectorFactory(selectors);

        // If no fieldName is provided, use the primary selector.
        if (fieldName == null)
            return primarySelector;

        // use field selector only if fieldName is provided
        var fieldSelector = ValidatorOptions.Global.ValidatorSelectors.MemberNameValidatorSelectorFactory([fieldName]);

        // Combine the primary and field selector using Boolean AND semantics.
        return new BooleanAndCompositeSelector(
            primarySelector,
            fieldSelector);
    }

    /// <summary>
    /// Determines whether any rule sets are defined either in the current instance or provided as an argument.
    /// </summary>
    /// <param name="ruleSetProperty">An optional object that, if it is an <see cref="IEnumerable{String}"/>, is checked for the presence of rule set
    /// names. If <see langword="null"/>, only the current instance is considered.</param>
    /// <returns>true if at least one rule set exists in the current instance or in the provided <paramref
    /// name="ruleSetProperty"/>; otherwise, false.</returns>
    private bool HasAnyRuleSets(object? ruleSetProperty = null)
    {
        if (RuleSets?.Any() == true)
            return true;

        return ruleSetProperty is IEnumerable<string> ruleSets && ruleSets.Any();
    }

    /// <summary>
    /// Applies validation results to the form's validation message store, clearing previous messages
    /// and adding new validation error messages for each field.
    /// </summary>
    /// <param name="validationResults">The validation results containing validation errors to display.</param>
    /// <param name="fieldIdentifier">The field identifier for the specific field being validated, or null for the entire model.</param>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "PathResolver.FindField documents the public-property preservation requirement for nested field paths in trimmed apps.")]
    private void ApplyValidationResults(ValidationResult? validationResults, FieldIdentifier? fieldIdentifier = null)
    {
        validationResults ??= new ValidationResult();

        // clear previous messages for the field or all fields
        if (fieldIdentifier != null)
            _messages?.Clear(fieldIdentifier.Value);
        else
            _messages?.Clear();

        // if valid, nothing more to do
        if (validationResults.IsValid)
            return;

        var model = _currentContext?.Model;
        if (model == null)
            return;

        foreach (var validationFailure in validationResults.Errors)
        {
            // try to find the field by path, if that fails, create a new identifier
            var field = PathResolver.FindField(model, validationFailure.PropertyName)
                ?? new FieldIdentifier(model, validationFailure.PropertyName);

            // when validating a specific field, skip messages for other fields
            if (fieldIdentifier != null && !field.Equals(fieldIdentifier.Value))
                continue;

            // message store handles multiple messages per field
            _messages?.Add(field, validationFailure.ErrorMessage);
        }
    }

    /// <summary>
    /// Determines whether the requested form-level validation should run asynchronously.
    /// </summary>
    /// <param name="eventArgs">The event arguments for the validation request.</param>
    /// <returns>
    /// <see langword="true"/> if validation was requested through <c>ValidateAsync</c>; otherwise, <see langword="false"/>.
    /// </returns>
    private bool GetAsyncMode(ValidationRequestedEventArgs eventArgs)
    {
#if NET11_0_OR_GREATER
        return ValidationRequestedEventArgsAccessor.GetAsyncMode(eventArgs);
#else
        return _currentContext?.Properties.TryGetValue(AsyncRequestProperty, out var asyncRequest) == true
            && asyncRequest is true;
#endif
    }


    /// <summary>
    /// Performs cleanup when the component is being disposed.
    /// This method can be overridden by derived classes to provide additional cleanup logic.
    /// </summary>
    /// <param name="disposing">
    /// <c>true</c> if the method is being called from the <see cref="IDisposable.Dispose"/> method;
    /// <c>false</c> if it's being called from a finalizer.
    /// </param>
    protected virtual void Dispose(bool disposing)
    {
    }

    /// <summary>
    /// Releases all resources used by the <see cref="FluentValidator"/> component.
    /// This includes clearing validation messages and unsubscribing from EditContext events.
    /// </summary>
    void IDisposable.Dispose()
    {
        _messages?.Clear();

        if (_currentContext != null)
        {
            _currentContext.OnFieldChanged -= OnFieldChanged;
            _currentContext.OnValidationRequested -= OnValidationRequested;
            _currentContext.NotifyValidationStateChanged();
        }

        Dispose(disposing: true);

        GC.SuppressFinalize(this);
    }


    /// <summary>
    /// Resolves the appropriate <see cref="IValidator"/> for the given model type from the service provider.
    /// </summary>
    /// <param name="serviceProvider">The service provider to resolve the validator from.</param>
    /// <param name="modelType">The type of the model to validate.</param>
    /// <returns>An instance of <see cref="IValidator"/> for the specified model type, or <c>null</c> if not found.</returns>
    [RequiresDynamicCode("Resolving validators by runtime model type creates IValidator<T> dynamically. For AOT and iOS, pass a validator to the Validator parameter or manually register validators and ensure the closed generic validator service is preserved.")]
    [RequiresUnreferencedCode("Resolving validators by runtime model type may require the closed generic IValidator<T> service to be preserved. For AOT and iOS, pass a validator to the Validator parameter when possible.")]
    private static IValidator? ResolveValidator(IServiceProvider serviceProvider, Type modelType)
    {
        var validatorType = _validatorTypeCache.GetOrAdd(modelType, static t => typeof(IValidator<>).MakeGenericType(t));
        return serviceProvider.GetService(validatorType) as IValidator;
    }

    /// <summary>
    /// Creates a validation context without compiling expression trees so the component can run in AOT environments.
    /// </summary>
    /// <param name="model">The model instance to validate.</param>
    /// <param name="propertyChain">The optional property chain for field-level validation.</param>
    /// <param name="selector">The validator selector to use.</param>
    /// <returns>A validation context for the supplied model.</returns>
    [RequiresDynamicCode("Creating a closed ValidationContext<T> for a runtime model type requires generic type construction. This path does not compile expressions and is compatible with AOT when the model type is preserved.")]
    [RequiresUnreferencedCode("Creating a closed ValidationContext<T> for a runtime model type requires the matching FluentValidation context constructor to be preserved.")]
    private static IValidationContext CreateValidationContext(object model, PropertyChain? propertyChain, IValidatorSelector selector)
    {
        var contextType = _validationContextTypeCache.GetOrAdd(model.GetType(), static t => typeof(ValidationContext<>).MakeGenericType(t));
        return (IValidationContext)Activator.CreateInstance(contextType, model, propertyChain, selector)!;
    }

#if NET11_0_OR_GREATER
    /// <summary>
    /// Provides access to non-public members of <see cref="ValidationRequestedEventArgs"/>.
    /// </summary>
    internal static class ValidationRequestedEventArgsAccessor
    {
        /// <summary>
        /// Gets a value indicating whether validation was requested asynchronously through <c>EditContext.ValidateAsync</c>.
        /// </summary>
        /// <param name="eventArgs">The event arguments for the validation request.</param>
        /// <returns><see langword="true"/> if validation was requested asynchronously; otherwise, <see langword="false"/>.</returns>
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsAsync")]
        public static extern bool GetAsyncMode(ValidationRequestedEventArgs eventArgs);
    }
#endif
}


