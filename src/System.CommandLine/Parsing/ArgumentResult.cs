// Copyright (c) .NET Foundation and contributors. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Collections.Generic;
using System.CommandLine.Binding;
using System.Linq;

namespace System.CommandLine.Parsing
{
    /// <summary>
    /// Represents a result produced when parsing an <see cref="Argument"/>.
    /// </summary>
    public sealed class ArgumentResult : SymbolResult
    {
        private ArgumentConversionResult? _conversionResult;
        private bool _validatorsHaveBeenRun;
        private bool _onlyTakeHasBeenCalled;
        private bool _onlyTakeCalledInActiveConversion;
        private int _activeConversions;

        internal ArgumentResult(
            Argument argument,
            SymbolResultTree symbolResultTree,
            SymbolResult? parent) : base(symbolResultTree, parent)
        {
            Argument = argument ?? throw new ArgumentNullException(nameof(argument));
        }

        /// <summary>
        /// Gets the argument to which the result applies.
        /// </summary>
        public Argument Argument { get; }

        public bool Implicit { get; private set; }

        internal ArgumentConversionResult GetArgumentConversionResult()
        {
            bool calledByOuterConversion = BeginConversion();

            try
            {
                if (_conversionResult is not null)
                {
                    if (!_validatorsHaveBeenRun && Argument.HasValidators)
                    {
                        // GetValueOrDefault was called before GetArgumentConversionResult,
                        // which cached a conversion result without running validators.
                        // Run them now so that validators like AcceptExistingOnly() are not skipped.
                        _validatorsHaveBeenRun = true;
                        for (var i = 0; i < Argument.Validators.Count; i++)
                        {
                            Argument.Validators[i](this);
                        }

                        // If a validator read an argument that passed tokens on to this one, the result was cleared.
                        // Convert the new tokens, but don't run the validators twice.
                        _validatorsHaveBeenRun = true;
                    }

                    return _conversionResult ??= ValidateAndConvert(useValidators: false);
                }

                return _conversionResult = ValidateAndConvert(useValidators: true);
            }
            finally
            {
                EndConversion(calledByOuterConversion);
            }
        }

        private ArgumentConversionResult ConvertWithoutValidators()
        {
            bool calledByOuterConversion = BeginConversion();

            try
            {
                return ValidateAndConvert(useValidators: false);
            }
            finally
            {
                EndConversion(calledByOuterConversion);
            }
        }

        // Conversions can be nested, and a finished inner one must not count as a call made by the outer one.
        private bool BeginConversion()
        {
            _activeConversions++;

            return _onlyTakeCalledInActiveConversion;
        }

        private void EndConversion(bool calledByOuterConversion)
        {
            _activeConversions--;
            _onlyTakeCalledInActiveConversion = calledByOuterConversion;
        }

        /// <summary>
        /// Gets the parsed value or the default value for <see cref="Argument"/>.
        /// </summary>
        /// <returns>The parsed value or the default value for <see cref="Argument"/>.</returns>
        public T GetValueOrDefault<T>() =>
            (_conversionResult ??= ConvertWithoutValidators())
                .ConvertIfNeeded(typeof(T))
                .GetValueOrDefault<T>();

        /// <summary>
        /// Specifies the maximum number of tokens to consume for the argument. Remaining tokens are passed on and can be consumed by later arguments, or will otherwise be added to <see cref="ParseResult.UnmatchedTokens"/>.
        /// </summary>
        /// <param name="numberOfTokens">The number of tokens to take. The rest are passed on.</param>
        /// <exception cref="ArgumentOutOfRangeException"><c>numberOfTokens - Value</c> must be at least 1.</exception>
        /// <exception cref="InvalidOperationException">This method is called more than once.</exception>
        /// <exception cref="NotSupportedException">An Option has a CustomParser delegate that receives an ArgumentResult as a parameter and calls the OnlyTake method of that ArgumentResult.</exception>
        public void OnlyTake(int numberOfTokens)
        {
            if (numberOfTokens < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(numberOfTokens), numberOfTokens, "Value must be at least 1.");
            }

            if (_onlyTakeHasBeenCalled)
            {
                throw new InvalidOperationException($"{nameof(OnlyTake)} can only be called once.");
            }

            if (Parent is OptionResult)
            {
                throw new NotSupportedException($"{nameof(OnlyTake)} is supported only for a {nameof(Command)}-owned {nameof(ArgumentResult)}");
            }

            _onlyTakeHasBeenCalled = true;
            _onlyTakeCalledInActiveConversion = _activeConversions > 0;

            if (_tokens is null || numberOfTokens >= _tokens.Count)
            {
                return;
            }

            CommandResult parent = (CommandResult)Parent!;
            var arguments = parent.Command.Arguments;
            int argumentIndex = arguments.IndexOf(Argument);
            int nextArgumentIndex = argumentIndex + 1;
            List<Token> passedOn = TakeTokensAfter(numberOfTokens);

            while (passedOn.Count > 0 && nextArgumentIndex < arguments.Count)
            {
                Argument nextArgument = parent.Command.Arguments[nextArgumentIndex];

                if (nextArgument.Arity.MaximumNumberOfValues == 0)
                {
                    nextArgumentIndex++;
                    continue;
                }

                ArgumentResult nextArgumentResult;

                if (SymbolResultTree.TryGetValue(nextArgument, out SymbolResult? symbolResult))
                {
                    nextArgumentResult = (ArgumentResult)symbolResult;
                }
                else
                {
                    // it might have not been parsed yet or due too few arguments, so we add it now
                    nextArgumentResult = new ArgumentResult(nextArgument, SymbolResultTree, Parent);
                    SymbolResultTree.Add(nextArgument, nextArgumentResult);
                }

                // The passed on tokens precede the ones the next argument already has on the command line,
                // so they go first and whatever no longer fits is passed on to the argument after it.
                passedOn.AddRange(nextArgumentResult.Tokens);
                nextArgumentResult._tokens = passedOn;
                passedOn = nextArgumentResult.TakeTokensAfter(nextArgument.Arity.MaximumNumberOfValues);

                // AcceptOnlyFromAmong only checks tokens that belong to its own argument.
                foreach (Token token in nextArgumentResult._tokens)
                {
                    if (token.Symbol is Argument)
                    {
                        token.Symbol = nextArgument;
                    }
                }

                // A value read before its tokens changed is stale and has to be converted again.
                nextArgumentResult._conversionResult = null;
                nextArgumentResult._validatorsHaveBeenRun = false;

                // The new conversion can call OnlyTake again, but one that is still running can't call it twice.
                nextArgumentResult._onlyTakeHasBeenCalled = nextArgumentResult._onlyTakeCalledInActiveConversion;
                nextArgumentResult.Implicit = false;

                nextArgumentIndex++;
            }

            CommandResult rootCommand = parent;
            // When_tokens_are_passed_on_by_custom_parser_on_last_argument_then_they_become_unmatched_tokens
            foreach (Token unmatched in passedOn)
            {
                SymbolResultTree.AddUnmatchedToken(unmatched, parent, rootCommand);
            }
        }

        private List<Token> TakeTokensAfter(int count)
        {
            if (_tokens is null || _tokens.Count <= count)
            {
                return new();
            }

            List<Token> removed = _tokens.GetRange(count, _tokens.Count - count);
            _tokens.RemoveRange(count, removed.Count);

            return removed;
        }

        /// <inheritdoc/>
        public override string ToString() => $"{nameof(ArgumentResult)} {Argument.Name}: {string.Join(" ", Tokens.Select(t => $"<{t.Value}>"))}";

        /// <inheritdoc/>
        public override void AddError(string errorMessage)
        {
            SymbolResultTree.AddError(new ParseError(errorMessage, AppliesToPublicSymbolResult));
            _conversionResult = ArgumentConversionResult.Failure(this, errorMessage, ArgumentConversionResultType.Failed);
        }

        private ArgumentConversionResult ValidateAndConvert(bool useValidators)
        {
            if (!ArgumentArity.Validate(this, out ArgumentConversionResult? arityFailure))
            {
                return ReportErrorIfNeeded(arityFailure);
            }

            // There is nothing that stops user-defined Validator from calling ArgumentResult.GetValueOrDefault.
            // In such cases, we can't call the validators again, as it would create infinite recursion.
            // GetArgumentConversionResult => ValidateAndConvert => Validator
            //        => GetValueOrDefault => ValidateAndConvert (again)
            if (useValidators && Argument.HasValidators)
            {
                _validatorsHaveBeenRun = true;

                for (var i = 0; i < Argument.Validators.Count; i++)
                {
                    Argument.Validators[i](this);
                }

                // A validator can read an argument that passes tokens on to this one, which resets the flag.
                _validatorsHaveBeenRun = true;

                // validator provided by the user might report an error, which sets _conversionResult
                if (_conversionResult is not null)
                {
                    return _conversionResult;
                }
            }

            if (Argument.HasDefaultValue && Parent!.UseDefaultValueFor(this))
            {
                var defaultValue = Argument.GetDefaultValue(this);

                Implicit = true;

                // default value factory provided by the user might report an error, which sets _conversionResult
                if (_conversionResult is not null)
                {
                    return _conversionResult;
                }

                return ArgumentConversionResult.Success(this, defaultValue);
            }

            if (Argument.ConvertArguments is null)
            {
                return Argument.Arity.MaximumNumberOfValues switch
                {
                    1 when _tokens is null => ArgumentConversionResult.None(this),
                    1 when _tokens is not null => ArgumentConversionResult.Success(this, _tokens[0]),
                    _ => ArgumentConversionResult.Success(this, Tokens)
                };
            }

            var success = Argument.ConvertArguments(this, out var value);

            // default value factory provided by the user might report an error, which sets _conversionResult
            if (_conversionResult is not null)
            {
                return _conversionResult;
            }

            if (value is ArgumentConversionResult conversionResult)
            {
                return ReportErrorIfNeeded(conversionResult);
            }

            if (success)
            {
                return ArgumentConversionResult.Success(this, value);
            }

            return ReportErrorIfNeeded(
                ArgumentConversionResult.ArgumentConversionCannotParse(
                    this,
                    Argument.ValueType,
                    Tokens.Count > 0
                        ? Tokens[0].Value
                        : ""));

            ArgumentConversionResult ReportErrorIfNeeded(ArgumentConversionResult result)
            {
                if (result.Result >= ArgumentConversionResultType.Failed)
                {
                    SymbolResultTree.AddError(new ParseError(result.ErrorMessage!, AppliesToPublicSymbolResult));
                }

                return result;
            }
        }

        /// <summary>
        /// Since Option.Argument is an internal implementation detail, this ArgumentResult applies to the OptionResult in public API if the parent is an OptionResult.
        /// </summary>
        private SymbolResult AppliesToPublicSymbolResult =>
            Parent is OptionResult optionResult ? optionResult : this;
    }
}
