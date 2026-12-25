---
title: Ignore mutations
sidebar_position: 35
custom_edit_url: https://github.com/stryker-mutator/stryker-net/edit/master/docs/ignore-mutations.md
---
# Ignore mutations

There are several ways of ignoring mutations in Stryker.NET. By using these options together you have fine grained control over which mutation should be tested and which should be ignored.

## Ignore mutations option

Every occurrence of a specific mutation type can be ignored using the [ignore mutations](./configuration.md#ignore-mutations-string) option.

``` json
"stryker-config": {
    "ignore-mutations": [
        "string"
    ]
}
```

## Ignore methods option

Specific method calls can be ignored using the [ignore methods](./configuration.md#ignore-methods-string) option.

``` json
"stryker-config": {
    "ignore-methods": [
        "*Log", // Ignores all methods ending with Log
        "Console.Write*", // Ignores all methods starting with Write in the class Console
        "*Exception.ctor" // Ignores all exception constructors
    ]
}
```

_Note that this only ignores mutation inside the method calls, not the method declaration._

## Mutate option

Whole files can be ignored using the [mutate](./configuration.md#mutate-glob) option.

``` json
"stryker-config": {
    "mutate": ["!**/*.Generated.cs"]
}
```

Or on command line: `-m "!**/*.Generated.cs"`

## ExcludeFromCodeCoverage attribute

Mutants inside a class or member marked with `[ExcludeFromCodeCoverage]` are ignored.

For a `partial` class, only the part that has the attribute is excluded. Mutants in the other parts of the same class are still tested. C# does not allow the attribute to be repeated on another part, so add a [Stryker comment](#stryker-comments) above the other parts instead.

```csharp
// SomeClass.Part1.cs
[ExcludeFromCodeCoverage]
public partial class SomeClass
{
    public int Add(int x, int y) => x + y; // won't be mutated
}

// SomeClass.Part2.cs
// Stryker disable once all
public partial class SomeClass
{
    public int Multiply(int x, int y) => x * y; // won't be mutated
}
```

## Stryker comments

### Overview
It's also possible to filter mutants at the source code level using special comments. This filtering gives the most fine-grained level of control.

The syntax for the comments is: `Stryker [disable|restore][once][all| mutator list][: reason for disabling]`

`// Stryker disable all` marks all mutants as ignored from that line to the end of the enclosing block.

`// Stryker restore all` re-enables all mutants from that line to the end of the enclosing block.

Directly above a type, a member, a local function, or a standalone block, these comments affect only that element. However, a `disable all` comment before any code in the file affects the whole file, even if it's directly above the first type.

`// Stryker disable once all` will mark mutants as ignored for next line only.

`// Stryker disable all: we do not want to test this` has the same scope as `// Stryker disable all` and marks the mutants as ignored with comment: 'we do not want to test this'.

`// Stryker disable once Arithmetic,Update` will only disable Arithmetic and Update mutants on the next line.

For the complete list of the types of mutators you may ignore, check out the [mutations](./mutations.md) page. For each mutator, use the name in parentheses. For example: to ignore `Boolean Literals (boolean)`, comment `// Stryker disable once Boolean`.

### Why ignore specific mutations?

Reasons for ignoring some mutations:

- The mutation always causes a timeout, ignoring it will speed up Stryker in future runs
- The mutation is invalid in this specific case
- The mutation can't be killed by any reasonable unit test

Be carefull to not ignore too many mutations, the goal isn't to reach 100% score, but to improve your actual coverage.

### Technical considerations
**Format and placement**:
Stryker supports both single (//) and multi-line (/\* \*/) comments. We recommend using single-line comments on dedicated lines for clarity and scope control.
You should use /\* \*/ format only when constrained so by code style rules.
**Scope and limitations**:
- 'once` means that ALL mutations within the next SYNTAX CONSTRUCT will be mark as ignored. This usually means the next statement.
But if used at the beginning of a block, it will apply to ALL MUTATIONS WITHIN THAT BLOCK. Same for a whole method or even a class.
- 'once' can also be used within an expression if you want fine grained control. Eg
```csharp
x = x + 
// Stryker disable once Arithmetic
SomeMethod(x*5)
* SomeOtherMethod(x/2);
```
will only mark mutations impacting `SomeMethod(x*5)` as ignored, keeping every other mutations in the expression.
- while multi line comments can be used anywhere within the code, Stryker may not be able to identify which part of the code they refer to.
Meaning you may get what you expect. This is due to how Stryker and the Roslyn compiler interact. That is why we recommend using single line comments.

### Examples

```csharp
var i = 0;
var y = 10;
// Stryker disable all : for explanatory reasons
i++; // won't be mutated
y++; // won't be mutated
// Stryker restore all
i--; // will be mutated
i++; // will be mutated
// Stryker disable once Arithmetic
y++; // will be mutated
// Stryker disable once Arithmetic,Update
i--; // won't be mutated
```
