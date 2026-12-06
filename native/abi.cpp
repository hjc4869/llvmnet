#include <algorithm>
#include <llvm-c/Core.h>
#include <llvm/Bitcode/BitcodeWriter.h>
#include <llvm/IR/Constants.h>
#include <llvm/IR/IRBuilder.h>
#include <llvm/IR/Instructions.h>
#include <llvm/IR/InlineAsm.h>
#include <llvm/IR/Module.h>
#include <llvm/IRReader/IRReader.h>
#include <llvm/Support/CBindingWrapping.h>
#include <llvm/Support/FileSystem.h>
#include <llvm/Support/SourceMgr.h>
#include <llvm/Support/raw_ostream.h>

// Records the ABI tag, which every object of a link must share, and the ISA level (--isa) unless it is the baseline:
// objects of different levels link, and the image records the levels its objects were compiled for. LLVM IR that llvmnet
// wrote (-S) already carries them (review 1.15): the same tag is kept, another one is an error (2), as the IR keeps the
// ABI it was compiled for, and the levels are joined. Returns 1 when the file cannot be read or written.
extern "C" __attribute__((visibility("default"))) int llvmnet_stamp_abi(const char *path, const char *tag, const char *isa, int textual, char **message)
{
    llvm::LLVMContext context;
    llvm::SMDiagnostic diagnostic;
    auto module = llvm::parseIRFile(path, diagnostic, context);
    if (!module) {
        std::string text = "Cannot parse object while recording llvmnet ABI: " + diagnostic.getMessage().str();
        *message = LLVMCreateMessage(text.c_str());
        return 1;
    }
    if (llvm::Metadata *existing = module->getModuleFlag("llvmnet.abi")) {
        auto *recorded = llvm::dyn_cast<llvm::MDString>(existing);
        if (!recorded || recorded->getString() != tag) {
            std::string text = "LLVM IR compiled for the " + (recorded ? recorded->getString().str() : std::string("unknown")) + " ABI cannot be compiled for " +
                tag + ": IR keeps the ABI it was compiled for, so compile its source with this --runtime mode";
            *message = LLVMCreateMessage(text.c_str());
            return 2;
        }
    } else {
        module->addModuleFlag(llvm::Module::Error, "llvmnet.abi", llvm::MDString::get(context, tag));
    }
    if (*isa) {
        std::vector<llvm::Metadata *> levels;
        if (auto *tuple = llvm::dyn_cast_or_null<llvm::MDTuple>(module->getModuleFlag("llvmnet.isa")))
            for (const llvm::MDOperand &operand : tuple->operands())
                if (auto *level = llvm::dyn_cast<llvm::MDString>(operand); level && level->getString() != isa)
                    levels.push_back(level);
        levels.push_back(llvm::MDString::get(context, isa));
        module->setModuleFlag(llvm::Module::AppendUnique, "llvmnet.isa", llvm::MDTuple::get(context, levels));
    }
    std::error_code error;
    llvm::raw_fd_ostream destination(path, error, llvm::sys::fs::OF_None);
    if (error) {
        *message = LLVMCreateMessage(error.message().c_str());
        return 1;
    }
    if (textual) module->print(destination, nullptr);
    else llvm::WriteBitcodeToFile(*module, destination);
    destination.close();
    if (destination.has_error()) {
        *message = LLVMCreateMessage(destination.error().message().c_str());
        return 1;
    }
    return 0;
}

// The ISA levels a linked module's objects recorded, sorted and comma-separated; empty when all are the baseline.
extern "C" __attribute__((visibility("default"))) char *llvmnet_isa_levels(LLVMModuleRef moduleRef)
{
    std::vector<std::string> levels;
    if (auto *tuple = llvm::dyn_cast_or_null<llvm::MDTuple>(llvm::unwrap(moduleRef)->getModuleFlag("llvmnet.isa")))
        for (auto &operand : tuple->operands())
            if (auto *level = llvm::dyn_cast<llvm::MDString>(operand)) levels.push_back(level->getString().str());
    std::sort(levels.begin(), levels.end());
    levels.erase(std::unique(levels.begin(), levels.end()), levels.end());
    std::string joined;
    for (auto &level : levels) joined += (joined.empty() ? "" : ",") + level;
    return LLVMCreateMessage(joined.c_str());
}

extern "C" __attribute__((visibility("default"))) LLVMModuleRef llvmnet_create_native_shim(LLVMModuleRef source)
{
    auto *input = llvm::unwrap(source);
    auto *module = new llvm::Module("llvmnet-native-abi", input->getContext());
    module->setDataLayout(input->getDataLayout());
    module->setTargetTriple(input->getTargetTriple());
    return llvm::wrap(module);
}

extern "C" __attribute__((visibility("default"))) unsigned llvmnet_wrap_vector_invokes(LLVMModuleRef sourceRef)
{
    auto *module = llvm::unwrap(sourceRef);
    std::vector<llvm::InvokeInst *> invokes;
    for (auto &function : *module)
        for (auto &block : function)
            if (auto *invoke = llvm::dyn_cast<llvm::InvokeInst>(block.getTerminator()))
                if (invoke->getType()->isVectorTy()) invokes.push_back(invoke);
    for (auto *invoke : invokes) {
        auto &context = module->getContext();
        auto *resultType = llvm::StructType::get(context, llvm::ArrayRef<llvm::Type *>{invoke->getType()});
        std::vector<llvm::Type *> parameters;
        std::vector<llvm::Value *> arguments;
        std::vector<llvm::AttributeSet> attributes;
        for (unsigned index = 0; index < invoke->arg_size(); ++index) {
            parameters.push_back(invoke->getArgOperand(index)->getType());
            arguments.push_back(invoke->getArgOperand(index));
            attributes.push_back(invoke->getAttributes().getParamAttrs(index));
        }
        parameters.push_back(invoke->getCalledOperand()->getType());
        arguments.push_back(invoke->getCalledOperand());
        attributes.push_back({});
        auto wrapperAttributes = llvm::AttributeList::get(context, invoke->getAttributes().getFnAttrs(), {}, attributes);
        auto *signature = llvm::FunctionType::get(resultType, parameters, false);
        auto *wrapper = llvm::Function::Create(signature, llvm::GlobalValue::InternalLinkage, "__llvmnet_vector_invoke", module);
        wrapper->setAttributes(wrapperAttributes);
        auto *entry = llvm::BasicBlock::Create(context, "entry", wrapper);
        llvm::IRBuilder<> builder(entry);
        std::vector<llvm::Value *> forwarded;
        for (unsigned index = 0; index < invoke->arg_size(); ++index) forwarded.push_back(wrapper->getArg(index));
        auto *call = builder.CreateCall(invoke->getFunctionType(), wrapper->getArg(invoke->arg_size()), forwarded);
        call->setAttributes(invoke->getAttributes());
        call->setCallingConv(invoke->getCallingConv());
        builder.CreateRet(builder.CreateInsertValue(llvm::PoisonValue::get(resultType), call, 0));
        auto *normal = invoke->getNormalDest();
        auto *continuation = llvm::BasicBlock::Create(context, "vector.result", invoke->getFunction(), normal);
        normal->replacePhiUsesWith(invoke->getParent(), continuation);
        llvm::IRBuilder<> replacement(invoke);
        auto *wrapped = replacement.CreateInvoke(wrapper, continuation, invoke->getUnwindDest(), arguments);
        wrapped->setAttributes(wrapperAttributes);
        llvm::IRBuilder<> resume(continuation);
        auto *value = resume.CreateExtractValue(wrapped, 0);
        resume.CreateBr(normal);
        invoke->replaceAllUsesWith(value);
        invoke->eraseFromParent();
    }
    return invokes.size();
}

// A forwarder for a native object's function (SV-15): an exported function of the same signature, attributes and
// calling convention that tail-calls it, so that translated code can call a function the object keeps hidden directly,
// without a thunk's buffer.
extern "C" __attribute__((visibility("default"))) void llvmnet_add_native_forwarder(LLVMModuleRef shimRef, LLVMValueRef functionRef, const char *exportName)
{
    auto *module = llvm::unwrap(shimRef);
    auto *source = llvm::cast<llvm::Function>(llvm::unwrap(functionRef));
    llvm::FunctionCallee target = module->getOrInsertFunction(source->getName(), source->getFunctionType());
    auto *forwarder = llvm::Function::Create(source->getFunctionType(), llvm::GlobalValue::ExternalLinkage, exportName, module);
    forwarder->setAttributes(source->getAttributes());
    forwarder->setCallingConv(source->getCallingConv());
    llvm::IRBuilder<> builder(llvm::BasicBlock::Create(module->getContext(), "entry", forwarder));
    std::vector<llvm::Value *> arguments;
    for (auto &argument : forwarder->args()) arguments.push_back(&argument);
    auto *call = builder.CreateCall(target, arguments);
    call->setAttributes(source->getAttributes());
    call->setCallingConv(source->getCallingConv());
    call->setTailCallKind(llvm::CallInst::TCK_MustTail);
    if (call->getType()->isVoidTy()) builder.CreateRetVoid();
    else builder.CreateRet(call);
}

// Whether a call's arguments fit a function type: its parameters' types first, and any more only if it is variadic.
static bool fits(llvm::FunctionType *type, llvm::ArrayRef<llvm::Value *> arguments)
{
    if (arguments.size() < type->getNumParams() || (arguments.size() > type->getNumParams() && !type->isVarArg()))
        return false;
    for (unsigned index = 0; index < type->getNumParams(); ++index)
        if (arguments[index]->getType() != type->getParamType(index))
            return false;
    return true;
}

extern "C" __attribute__((visibility("default"))) void llvmnet_add_native_thunk(LLVMModuleRef shimRef, LLVMValueRef functionRef,
                                        LLVMValueRef callRef, const char *exportName)
{
    auto *module = llvm::unwrap(shimRef);
    auto *source = functionRef ? llvm::cast<llvm::Function>(llvm::unwrap(functionRef)) : nullptr;
    auto *callSource = callRef ? llvm::cast<llvm::CallBase>(llvm::unwrap(callRef)) : nullptr;
    auto *assembly = !source && callSource ? llvm::dyn_cast<llvm::InlineAsm>(callSource->getCalledOperand()) : nullptr;
    llvm::LLVMContext &context = module->getContext();
    llvm::Type *pointer = llvm::PointerType::getUnqual(context);
    auto *signature = llvm::FunctionType::get(llvm::Type::getVoidTy(context), {pointer, pointer}, false);
    auto *thunk = llvm::Function::Create(signature, llvm::GlobalValue::ExternalLinkage, exportName, module);
    auto *block = llvm::BasicBlock::Create(context, "entry", thunk);
    llvm::IRBuilder<> builder(block);
    std::vector<llvm::Type *> types;
    if (callSource) {
        for (auto &argument : callSource->args()) types.push_back(argument->getType());
    } else {
        for (auto *type : source->getFunctionType()->params()) types.push_back(type);
    }
    if (!source && !assembly) types.push_back(pointer);
    std::vector<llvm::Value *> arguments;
    uint64_t offset = 0;
    for (auto *type : types) {
        uint64_t alignment = module->getDataLayout().getABITypeAlign(type).value();
        offset = llvm::alignTo(offset, alignment);
        auto *address = builder.CreateGEP(builder.getInt8Ty(), thunk->getArg(1), builder.getInt64(offset));
        auto *argument = builder.CreateLoad(type, address);
        argument->setAlignment(llvm::Align(1));
        arguments.push_back(argument);
        offset += module->getDataLayout().getTypeAllocSize(type).getFixedValue();
    }
    llvm::FunctionCallee target;
    if (source) {
        // The declaration's type, unless the call passes what does not fit it (a call through a cast function pointer, or
        // through another prototype than the definition's): then the call site's parameters with the declaration's result,
        // which the wrapper returns (review 1.28).
        llvm::FunctionType *type = source->getFunctionType();
        if (callSource && !fits(type, arguments))
            type = llvm::FunctionType::get(type->getReturnType(), callSource->getFunctionType()->params(), callSource->getFunctionType()->isVarArg());
        target = module->getOrInsertFunction(source->getName(), type);
    } else if (assembly) {
        target = llvm::FunctionCallee(callSource->getFunctionType(), assembly);
    } else {
        target = llvm::FunctionCallee(callSource->getFunctionType(), arguments.back());
        arguments.pop_back();
    }
    auto *call = builder.CreateCall(target, arguments);
    call->setCallingConv(callSource ? callSource->getCallingConv() : source->getCallingConv());
    llvm::AttributeList attributes = callSource ? callSource->getAttributes() : source->getAttributes();
    if (callSource && callSource->getType() != call->getType())
        attributes = attributes.removeAttributesAtIndex(context, llvm::AttributeList::ReturnIndex);
    call->setAttributes(attributes);
    if (!call->getType()->isVoidTy())
        builder.CreateStore(call, thunk->getArg(0))->setAlignment(llvm::Align(1));
    builder.CreateRetVoid();
}